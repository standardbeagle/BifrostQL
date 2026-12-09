import { test, expect, Page } from '@playwright/test';
import { cell, dataRows, runQuickstart, sqlRows } from './helpers';

/**
 * The chart foundation: the chart's data table, which is also the keyboard
 * route to a category's rows. Every number is checked against SQL over the
 * same data.
 */

async function openCharts(page: Page) {
  const open = page.getByRole('button', { name: 'Charts', exact: true });
  await expect(open).toBeVisible({ timeout: 20_000 });
  await open.click();
  const chart = page.getByRole('region', { name: 'Chart panel' });
  await chart.getByLabel('Chart table').selectOption('orders');
  await chart.getByLabel('Chart dimension').selectOption('status');
  return chart;
}

test.describe('Chart data table (E-commerce)', () => {
  test.beforeEach(async ({ page }) => {
    await runQuickstart(page, 'E-commerce');
  });

  test('lists the drawn numbers and opens a category\'s rows from the keyboard', async ({ page }) => {
    const statuses = await sqlRows(page, 'SELECT status, COUNT(*) AS n FROM orders GROUP BY status ORDER BY status');
    expect(statuses.length).toBeGreaterThan(1);
    const chart = await openCharts(page);
    await expect(chart.locator('.bifrost-chart-preview')).toBeVisible({ timeout: 20_000 });

    const toggle = chart.getByRole('button', { name: 'Data table' });
    await expect(toggle).toHaveAttribute('aria-pressed', 'false');
    await toggle.click();
    await expect(toggle).toHaveAttribute('aria-pressed', 'true');
    const table = chart.getByRole('table', { name: 'Untitled chart' });
    await expect(table).toBeVisible();
    const rows = table.locator('tbody tr');
    await expect(rows).toHaveCount(statuses.length);
    for (const [index, expected] of statuses.entries()) {
      await expect(rows.nth(index).getByRole('rowheader')).toHaveText(String(expected.status));
      await expect(rows.nth(index).getByRole('cell').first()).toHaveText(String(expected.n));
    }

    // The last status's rows, opened from the keyboard alone.
    const target = statuses[statuses.length - 1];
    const show = table.getByRole('button', { name: `Show rows for ${String(target.status)}` });
    await show.focus();
    await expect(show).toBeFocused();
    await page.keyboard.press('Enter');
    await expect(page.getByRole('region', { name: 'Chart panel' })).toBeHidden();
    await expect(dataRows(page).first()).toBeVisible({ timeout: 20_000 });
    const shown = await dataRows(page).count();
    expect(shown).toBeLessThanOrEqual(Number(target.n));
    if (Number(target.n) <= 20) expect(shown).toBe(Number(target.n));
    const texts = await dataRows(page).evaluateAll((trs) => trs.map((tr) => tr.querySelector('td[data-col-id="status"]')?.textContent?.trim()));
    expect(new Set(texts)).toEqual(new Set([String(target.status)]));
    // Control: the unfiltered table holds other statuses.
    expect(statuses.some((row) => row.status !== target.status)).toBe(true);
    await expect(cell(dataRows(page).first(), 'status')).toHaveText(String(target.status));
  });
});
