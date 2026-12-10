import { test, expect } from '@playwright/test';
import { runQuickstart, sqlRows } from './helpers';

/**
 * Drill-down on the E-commerce quickstart: orders by year, drilled into 2025
 * by quarter, then into Q2 by month, each level a fresh server aggregate over
 * the drilled rows, its numbers checked against SQL.
 */
test.describe('Chart drill-down (E-commerce)', () => {
  test.beforeEach(async ({ page }) => {
    await runQuickstart(page, 'E-commerce');
  });

  test('drills year → quarter → month with a breadcrumb back up', async ({ page }) => {
    await sqlRows(page, `UPDATE orders SET ordered_at = CASE order_id % 4
      WHEN 0 THEN '2024-11-03 08:00:00' WHEN 1 THEN '2025-02-10 10:00:00' WHEN 2 THEN '2025-05-20 09:30:00' ELSE '2025-06-01 00:00:00' END`);
    const quarters = await sqlRows(page, `SELECT CASE WHEN ordered_at < '2025-04-01' THEN 'Q1 2025' ELSE 'Q2 2025' END AS q, COUNT(*) AS n
      FROM orders WHERE ordered_at >= '2025-01-01' GROUP BY q ORDER BY q`);
    const months = await sqlRows(page, `SELECT substr(ordered_at, 1, 7) AS m, COUNT(*) AS n FROM orders
      WHERE ordered_at >= '2025-04-01' AND ordered_at < '2025-07-01' GROUP BY m ORDER BY m`);
    expect(quarters.map((row) => row.q)).toEqual(['Q1 2025', 'Q2 2025']);
    expect(months.map((row) => row.m)).toEqual(['2025-05', '2025-06']);

    await page.getByRole('button', { name: 'Charts', exact: true }).click();
    const chart = page.getByRole('region', { name: 'Chart panel' });
    await chart.getByLabel('Chart table').selectOption('orders');
    await chart.getByLabel('Chart dimension').selectOption('ordered_at');
    await chart.getByLabel('Date grain').selectOption('year');
    await chart.getByRole('button', { name: 'Drill by calendar' }).click();
    await chart.getByRole('button', { name: 'Data table' }).click();
    const table = chart.getByRole('table', { name: 'Untitled chart' });
    await expect(table.getByRole('rowheader')).toHaveText(['2024', '2025'], { timeout: 20_000 });

    await table.getByRole('button', { name: 'Drill down into 2025' }).click();
    await expect(table.getByRole('rowheader')).toHaveText(['Q1 2025', 'Q2 2025'], { timeout: 20_000 });
    for (const [index, row] of quarters.entries()) await expect(table.locator('tbody tr').nth(index).getByRole('cell').first()).toHaveText(String(row.n));

    // Keyboard: focus the Q2 drill and press Enter.
    const q2 = table.getByRole('button', { name: 'Drill down into Q2 2025' });
    await q2.focus();
    await page.keyboard.press('Enter');
    await expect(table.getByRole('rowheader')).toHaveText(['May 2025', 'Jun 2025'], { timeout: 20_000 });
    for (const [index, row] of months.entries()) await expect(table.locator('tbody tr').nth(index).getByRole('cell').first()).toHaveText(String(row.n));
    const crumbs = chart.getByRole('navigation', { name: 'Drill levels' });
    await expect(crumbs.getByRole('listitem')).toHaveText(['All years', '2025', 'Q2 2025']);

    await crumbs.getByRole('button', { name: '2025', exact: true }).click();
    await expect(table.getByRole('rowheader')).toHaveText(['Q1 2025', 'Q2 2025'], { timeout: 20_000 });
  });
});
