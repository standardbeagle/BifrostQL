import { test, expect, Page } from '@playwright/test';
import { openTable, runQuickstart } from './helpers';

/**
 * Saved objects made from the secondary panes, against the real server and its
 * saved-object store (`/_saved-objects`):
 *  - UI-031: a report could not be made at all (the pane only ran saved ones);
 *  - report printing put the dark theme's light text on white paper and printed
 *    the whole shell around a one-screen clipped report;
 *  - UI-032: every dashboard Table tile failed "Cannot query field ... on type
 *    '<table>_paged'" (columns selected outside `data { }`).
 *  - Visualize (not covered by the review): the grid's Visualize hands its
 *    table to the Charts pane, which says what the chart still needs and
 *    draws it once a dimension is chosen.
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

  test('Visualize from the grid opens a chart of that table', async ({ page }) => {
    await openTable(page, 'orders');
    await page.getByRole('button', { name: 'Visualize', exact: true }).click();

    await expect(page.getByRole('button', { name: 'Charts', pressed: true })).toBeVisible();
    const chart = page.getByRole('region', { name: 'Chart panel' });
    await expect(chart.getByLabel('Chart table')).toHaveValue('orders');
    await expect(chart.getByRole('status').filter({ hasText: 'Choose a dimension.' })).toBeVisible();

    await chart.getByLabel('Chart dimension').selectOption('status');
    await expect(chart.locator('.bifrost-chart-preview')).toBeVisible({ timeout: 20_000 });
    await expect(chart.getByRole('alert')).toHaveCount(0);
  });

  // G-14 (judge claim: saved charts can't be deleted) and R1-24 (a second
  // save under a taken name added a duplicate entry). Delete shows beside Save
  // as soon as a chart is saved or opened; a taken name asks to replace.
  test('a saved chart can be replaced by name and deleted', async ({ page }) => {
    await openPane(page, 'Charts');
    const chart = page.getByRole('region', { name: 'Chart panel' });
    const draw = async () => {
      await chart.getByLabel('Chart table').selectOption('orders');
      await chart.getByLabel('Chart dimension').selectOption('status');
      await expect(chart.locator('.bifrost-chart-preview')).toBeVisible({ timeout: 20_000 });
      await chart.getByLabel('Chart name').fill('Orders by status');
    };
    const saved = chart.getByLabel('Open saved chart').locator('option', { hasText: 'Orders by status' });

    await draw();
    await chart.getByRole('button', { name: 'Save chart' }).click();
    await expect(chart.getByText('Saved "Orders by status".')).toBeVisible();
    await expect(chart.getByRole('button', { name: 'Delete chart' })).toBeVisible();
    await expect(saved).toHaveCount(1);

    await chart.getByRole('button', { name: 'New chart' }).click();
    await expect(chart.getByRole('button', { name: 'Delete chart' })).toHaveCount(0);
    await draw();
    await chart.getByRole('button', { name: 'Save chart' }).click();
    const replace = page.getByRole('dialog', { name: 'Replace "Orders by status"?' });
    await replace.getByRole('button', { name: 'Replace' }).click();
    await expect(replace).toHaveCount(0);
    await expect(chart.getByText('Saved "Orders by status".')).toBeVisible();
    await expect(saved).toHaveCount(1);

    await chart.getByRole('button', { name: 'Delete chart' }).click();
    await page.getByRole('dialog', { name: 'Delete chart?' }).getByRole('button', { name: 'Delete', exact: true }).click();
    await expect(chart.getByText('Deleted "Orders by status".')).toBeVisible();
    await expect(saved).toHaveCount(0);
  });
});
