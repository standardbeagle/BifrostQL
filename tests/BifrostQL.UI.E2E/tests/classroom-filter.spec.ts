import { test, expect, Page } from '@playwright/test';
import { runQuickstart, openTable, dataRows, selectOption, gridSettled } from './helpers';

/**
 * Field-filter happy paths. The toolbar filter is a Radix combobox (pick the
 * column) + a search input (the value) + a Filter button. Verifies numeric
 * equality narrowing and string "contains" matching, with no GraphQL error.
 */

async function applyFilter(page: Page, columnPattern: RegExp, value: string): Promise<void> {
  // First combobox in the table tools bar (a named region, not a <header>) is the filter-column selector.
  const columnSelect = page.getByRole('region', { name: 'Table tools' }).locator('[data-slot="select-trigger"]').first();
  await selectOption(page, columnSelect, columnPattern);
  await page.getByRole('region', { name: 'Table tools' }).locator('input[type="search"]').fill(value);
  await page.getByRole('button', { name: /^filter$/i }).click();
  // The unfiltered rows stay on screen until the filtered read lands; counting them
  // made "narrows the result set" fail with before == after.
  await gridSettled(page);
  await expect(dataRows(page).first()).toBeVisible({ timeout: 10_000 });
}

async function expectNoError(page: Page): Promise<void> {
  await expect(page.getByText(/Cannot query field|Unable to find|GraphQL error/i)).toHaveCount(0);
}

test.describe('Classroom field filter', () => {
  test.beforeEach(async ({ page }) => {
    await runQuickstart(page, 'Classroom');
  });

  test('filtering submissions by assignment narrows the result set', async ({ page }) => {
    await openTable(page, 'submissions');
    const before = await dataRows(page).count();

    await applyFilter(page, /assignment/i, '1');

    // assignment 1 has ~6 submissions of ~50, so the visible page genuinely
    // shrinks — a strict < proves the filter narrowed (>= would pass vacuously).
    // Polled: the settle in applyFilter can run before the grid goes busy.
    await expect.poll(() => dataRows(page).count(), { timeout: 10_000 }).toBeLessThan(before);
    await gridSettled(page);
    expect(await dataRows(page).count()).toBeGreaterThan(0);
    await expectNoError(page);
  });

  test('filtering assignments by course returns rows without error', async ({ page }) => {
    await openTable(page, 'assignments');
    await applyFilter(page, /course/i, '1');
    expect(await dataRows(page).count()).toBeGreaterThan(0);
    await expectNoError(page);
  });

  test('filtering students by first name uses contains matching', async ({ page }) => {
    await openTable(page, 'students');
    await applyFilter(page, /first.?name/i, 'a');
    expect(await dataRows(page).count()).toBeGreaterThan(0);
    await expectNoError(page);
  });
});
