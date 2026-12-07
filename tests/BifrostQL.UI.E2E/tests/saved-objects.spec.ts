import { test, expect, Page } from '@playwright/test';
import { runQuickstart } from './helpers';

/**
 * Saved objects made from the secondary panes, against the real server and its
 * saved-object store (`/_saved-objects`):
 *  - UI-031: a report could not be made at all (the pane only ran saved ones);
 *  - report printing put the dark theme's light text on white paper and printed
 *    the whole shell around a one-screen clipped report;
 *  - UI-032: every dashboard Table tile failed "Cannot query field ... on type
 *    '<table>_paged'" (columns selected outside `data { }`).
 */
async function openPane(page: Page, name: string): Promise<void> {
  const button = page.getByRole('button', { name, exact: true });
  await expect(button).toBeVisible({ timeout: 20_000 });
  await button.click();
}

test.describe('Saved objects (E-commerce)', () => {
  test.beforeEach(async ({ page }) => {
    await runQuickstart(page, 'E-commerce');
  });

  test('a report is made in the Reports pane, runs, and prints black on white', async ({ page }) => {
    await openPane(page, 'Reports');
    await page.getByRole('button', { name: 'New report' }).click();

    const editor = page.getByRole('form', { name: 'Report editor' });
    await editor.getByLabel('Report name').fill('Product list');
    await editor.getByLabel('Report table').selectOption({ label: 'Products' });
    await editor.getByRole('checkbox', { name: 'name', exact: true }).check();
    await editor.getByRole('button', { name: 'Save report' }).click();

    await expect(page.getByRole('button', { name: 'Product list', pressed: true })).toBeVisible();
    const report = page.locator('.bifrost-report');
    await expect(report.locator('tbody td').first()).toBeVisible({ timeout: 20_000 });

    await page.emulateMedia({ media: 'print' });
    await expect(page.locator('.bifrost-header')).toBeHidden();
    await expect(page.getByRole('navigation', { name: 'Saved reports' })).toBeHidden();
    const ink = await report.locator('tbody td').first().evaluate((el) => getComputedStyle(el).color);
    expect(ink).toBe('rgb(0, 0, 0)');
    const shell = await page.locator('.app-container').evaluate((el) => getComputedStyle(el).overflow);
    expect(shell).toBe('visible');
  });

  test('a dashboard Table tile shows rows, not a GraphQL error', async ({ page }) => {
    await openPane(page, 'Dashboards');
    const addTable = page.getByRole('button', { name: 'Add table' });
    await expect(addTable).toBeEnabled({ timeout: 20_000 });
    await addTable.click();

    const tile = page.getByRole('article', { name: 'Table tile tile' });
    await expect(tile.locator('.bifrost-dashboard-table tbody tr').first()).toBeVisible({ timeout: 20_000 });
    await expect(tile.getByText(/Table failed/)).toHaveCount(0);
  });
});
