import { readFile } from 'node:fs/promises';
import { test, expect, Page } from '@playwright/test';
import { runQuickstart, sqlRows } from './helpers';

/**
 * The BI visuals, pivot totals and exports, each number checked against SQL
 * over the same E-commerce data: a KPI card and a gauge with no dimension (one
 * `<table>Aggregate` with no groupBy), a stacked bar split by a second column,
 * the pivot's server totals, and the chart's CSV export.
 */

const fmt = (n: number) => n.toLocaleString('en-US');

async function openCharts(page: Page) {
  const open = page.getByRole('button', { name: 'Charts', exact: true });
  await expect(open).toBeVisible({ timeout: 20_000 });
  await open.click();
  const chart = page.getByRole('region', { name: 'Chart panel' });
  await chart.getByLabel('Chart table').selectOption('orders');
  return chart;
}

test.describe('BI visuals and exports (E-commerce)', () => {
  test.beforeEach(async ({ page }) => {
    await runQuickstart(page, 'E-commerce');
  });

  test('a KPI card and a gauge with no dimension show the server total', async ({ page }) => {
    const [{ n }] = await sqlRows(page, 'SELECT COUNT(*) AS n FROM orders');
    const total = Number(n);
    expect(total).toBeGreaterThan(0);

    const chart = await openCharts(page);
    await chart.getByLabel('Chart type').selectOption('kpi');
    await expect(chart.getByRole('group', { name: new RegExp(`^Count: ${fmt(total)}$`) })).toBeVisible({ timeout: 20_000 });
    await expect(chart.getByRole('alert')).toHaveCount(0);

    await chart.getByLabel('Chart type').selectOption('gauge');
    await chart.getByLabel('Chart target').fill(String(total * 2));
    await expect(chart.getByRole('img', { name: new RegExp(`^Count: ${fmt(total)} of target ${fmt(total * 2)} \\(50%\\)`) })).toBeVisible({ timeout: 20_000 });
  });

  test('a stacked bar splits each status by a second column, and Export CSV writes what it shows', async ({ page }) => {
    const expected = await sqlRows(page, 'SELECT status, COUNT(*) AS n FROM orders GROUP BY status');
    expect(expected.length).toBeGreaterThan(1);

    const chart = await openCharts(page);
    await chart.getByLabel('Chart dimension').selectOption('status');
    await chart.getByLabel('Chart type').selectOption('bar-stacked');
    await chart.getByLabel('Chart series').selectOption('customer_id');
    // More than one series per category: one segment per customer.
    await expect(chart.locator('.recharts-bar-rectangle').first()).toBeVisible({ timeout: 20_000 });
    await expect(chart.getByRole('alert')).toHaveCount(0);

    // Back to one series per measure for the CSV, so the file's rows are the statuses.
    await chart.getByLabel('Chart type').selectOption('bar');
    await expect(chart.locator('.recharts-bar-rectangle').first()).toBeVisible({ timeout: 20_000 });
    const download = page.waitForEvent('download');
    await chart.getByRole('button', { name: 'Export CSV' }).click();
    const file = await download;
    const text = await readFile(await file.path(), 'utf8');
    const lines = text.trim().split(/\r?\n/);
    const counts = new Map(expected.map((row) => [String(row.status), Number(row.n)]));
    expect(lines.length).toBe(counts.size + 1);
    for (const line of lines.slice(1)) {
      const [status, count] = line.split(',');
      expect(counts.get(status.replace(/"/g, '')), line).toBe(Number(count));
    }
  });

  test('pivot totals are the server totals, and a cell opens its rows', async ({ page }) => {
    const byRating = await sqlRows(page, 'SELECT rating, COUNT(*) AS n FROM reviews GROUP BY rating ORDER BY rating');
    const [{ n: all }] = await sqlRows(page, 'SELECT COUNT(*) AS n FROM reviews');
    expect(byRating.length).toBeGreaterThan(1);

    const open = page.getByRole('button', { name: 'Pivot', exact: true });
    await expect(open).toBeVisible({ timeout: 20_000 });
    await open.click();
    await page.getByLabel('Pivot table').selectOption('reviews');
    await page.getByLabel('Add pivot row').selectOption('is_verified');
    await page.getByLabel('Pivot columns').selectOption('rating');
    await page.getByLabel('Pivot value column').selectOption('review_id');
    await page.getByLabel('Pivot aggregate').selectOption('count');
    await page.getByLabel('Pivot cell formatting').selectOption('scale');

    const grid = page.locator('.bifrost-pivot-grid table');
    const foot = grid.locator('tfoot tr').last();
    await expect(foot.locator('td').last()).toHaveText(fmt(Number(all)), { timeout: 20_000 });
    const headers = (await grid.locator('thead tr').last().locator('th').allInnerTexts()).map((t) => t.trim());
    const footCells = (await foot.locator('td').allInnerTexts()).map((t) => t.trim());
    // The foot row's cells line up with the header's columns after the row-key column.
    for (const row of byRating) {
      const index = headers.indexOf(String(row.rating)) - 1;
      expect(index, `column ${row.rating}`).toBeGreaterThanOrEqual(0);
      expect(footCells[index], `total for rating ${row.rating}`).toBe(fmt(Number(row.n)));
    }

    const drill = grid.locator('tbody').getByRole('button', { name: /^Show rows for / }).first();
    await expect(drill).toBeVisible();
    await drill.click();
    await expect(page.getByRole('region', { name: 'Pivot panel' })).toHaveCount(0, { timeout: 20_000 });
  });
});
