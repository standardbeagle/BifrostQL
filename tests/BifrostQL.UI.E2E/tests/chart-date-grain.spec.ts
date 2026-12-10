import { test, expect } from '@playwright/test';
import { runQuickstart, sqlRows } from './helpers';

/**
 * A chart of orders over `ordered_at` grouped by each distinct instant and
 * bucketed months on the client, so past 100 instants it showed "Too many
 * categories (maximum 100)" instead of a chart. The chart now asks the
 * server for the period buckets (`ordersAggregate(groupByGrain:)`).
 */
test.describe('Chart over a date-time column (E-commerce)', () => {
  test.beforeEach(async ({ page }) => {
    await runQuickstart(page, 'E-commerce');
  });

  test('charts more than 100 distinct timestamps by month', async ({ page }) => {
    // 150 more orders, then every order moved into Jan..Oct 2025 at its own
    // minute: well over 100 distinct instants across a span that charts by month.
    await sqlRows(page, `INSERT INTO orders (status, ordered_at)
      WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 150)
      SELECT 'pending', '2025-01-01 00:00:00' FROM n`);
    // Spread by rank, not by id, so the seed's own ids do not matter: rank r
    // lands on day 2r (mod 300) of 2025, at minute r.
    await sqlRows(page, `UPDATE orders SET ordered_at = (
      SELECT datetime('2025-01-01', '+' || ((r.rn * 2) % 300) || ' days', '+' || r.rn || ' minutes')
      FROM (SELECT order_id, ROW_NUMBER() OVER (ORDER BY order_id) - 1 AS rn FROM orders) r
      WHERE r.order_id = orders.order_id)`);
    const [stats] = await sqlRows(page, 'SELECT COUNT(DISTINCT ordered_at) AS instants, MIN(ordered_at) AS first, MAX(ordered_at) AS last FROM orders');
    expect(Number(stats.instants)).toBeGreaterThan(100);
    expect(String(stats.first)).toMatch(/^2025-01-01 00:00/);
    expect(String(stats.last)).toMatch(/^2025-10-/);

    const sent: string[] = [];
    page.on('request', (request) => {
      const body = request.postData();
      if (body?.includes('ordersAggregate')) sent.push(body);
    });

    const open = page.getByRole('button', { name: 'Charts', exact: true });
    await expect(open).toBeVisible({ timeout: 20_000 });
    await open.click();
    const chart = page.getByRole('region', { name: 'Chart panel' });
    await chart.getByLabel('Chart table').selectOption('orders');
    await chart.getByLabel('Chart dimension').selectOption('ordered_at');

    await expect(chart.locator('.bifrost-chart-preview')).toBeVisible({ timeout: 20_000 });
    await expect(chart.getByText(/Too many categories/)).toHaveCount(0);
    await expect(chart.getByRole('alert')).toHaveCount(0);
    await expect(chart.getByText('Jan 2025', { exact: true }).first()).toBeVisible();
    await expect(chart.getByText('Oct 2025', { exact: true }).first()).toBeVisible();
    // One point per month, not per instant.
    await expect(chart.getByText(/^\w{3} 2025$/)).not.toHaveCount(0);
    expect(await chart.getByText(/^\w{3} 2025$/).count()).toBeLessThanOrEqual(12);

    // The buckets came from the server.
    expect(sent.some((body) => /groupByGrain/.test(body) && /grain\\?"?:\s*\\?"?month|grain: month/.test(body))).toBe(true);
  });
});
