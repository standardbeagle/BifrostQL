import { test, expect, Page, Locator } from '@playwright/test';
import { runQuickstart, sqlRows } from './helpers';

/**
 * Dashboard filter context on the E-commerce quickstart: a click on a bar
 * filters the other tiles (through order_items → orders), Ctrl-click adds a
 * value, a date-range slicer narrows every tile it reaches, a tile no link
 * reaches says so, and Clear all brings the totals back. Every number is
 * checked against SQL over the same rows, and the requests are checked for
 * the filter they carried.
 */

const tiles = (page: Page) => page.locator('.bifrost-dashboard-tile');
const countOf = (tile: Locator) => tile.locator('.bifrost-dashboard-count');

async function itemsFor(page: Page, where: string): Promise<string> {
  const [row] = await sqlRows(page, `SELECT COUNT(*) AS n FROM order_items i JOIN orders o ON o.order_id = i.order_id WHERE ${where}`);
  return Number(row.n).toLocaleString('en-US');
}

test.describe('Dashboard cross-filter and slicers (E-commerce)', () => {
  test.beforeEach(async ({ page }) => {
    await runQuickstart(page, 'E-commerce');
  });

  test('a bar click and a date slicer filter the other tiles, as SQL counts them', async ({ page }) => {
    test.setTimeout(120_000);
    // Three quarters of 2025, by order id, so a date range picks a known third.
    await sqlRows(page, `UPDATE orders SET ordered_at = CASE order_id % 3
      WHEN 0 THEN '2025-02-10 10:00:00' WHEN 1 THEN '2025-05-20 09:30:00' ELSE '2025-08-01 12:00:00' END`);
    const statuses = (await sqlRows(page, 'SELECT status FROM orders GROUP BY status ORDER BY status')).map((row) => String(row.status));
    expect(statuses.length).toBeGreaterThan(1);
    const total = await itemsFor(page, '1 = 1');
    const first = await itemsFor(page, `o.status = '${statuses[0]}'`);
    const firstTwo = await itemsFor(page, `o.status IN ('${statuses[0]}', '${statuses[1]}')`);
    const firstInQ2 = await itemsFor(page, `o.status = '${statuses[0]}' AND o.order_id % 3 = 1`);
    // Controls: each filter changes the number, so a tile that ignored it fails.
    expect(new Set([total, first, firstTwo]).size).toBe(3);
    expect(firstInQ2).not.toBe(first);

    // A saved chart of orders by status, for the dashboard to show.
    await page.getByRole('button', { name: 'Charts', exact: true }).click();
    const chart = page.getByRole('region', { name: 'Chart panel' });
    await chart.getByLabel('Chart table').selectOption('orders');
    await chart.getByLabel('Chart dimension').selectOption('status');
    // Saved charts outlive the test on the shared server: a name of its own
    // keeps it out of saved-objects.spec's "Orders by status" replace flow.
    const chartName = `Status filter ${Date.now()}`;
    await chart.getByLabel('Chart name').fill(chartName);
    await chart.getByRole('button', { name: 'Save chart' }).click();
    await expect(chart.getByText(`Saved "${chartName}".`)).toBeVisible();

    const sent: string[] = [];
    page.on('request', (request) => { const body = request.postData(); if (body?.includes('order_itemsAggregate')) sent.push(body); });

    await page.getByRole('button', { name: 'Dashboards', exact: true }).click();
    const pane = page.getByRole('region', { name: 'Dashboards' }).first();
    await expect(page.getByRole('button', { name: 'Add chart' })).toBeEnabled({ timeout: 20_000 });
    await page.getByRole('button', { name: 'Add chart' }).click();
    await tiles(page).last().getByLabel(/^Saved chart for/).selectOption({ label: chartName });
    await page.getByRole('button', { name: 'Add count' }).click();
    await tiles(page).last().getByLabel(/^Table for /).selectOption('order_items');
    await page.getByRole('button', { name: 'Add count' }).click();
    await tiles(page).last().getByLabel(/^Table for /).selectOption('products');
    await page.getByRole('button', { name: 'Add slicer' }).click();
    await tiles(page).last().getByLabel(/^Table for /).selectOption('orders');
    await page.getByRole('button', { name: 'View dashboard' }).click();

    const items = page.getByRole('article', { name: 'Count of Order Items tile' });
    const products = page.getByRole('article', { name: 'Count of Products tile' });
    const chartTile = page.getByRole('article', { name: `${chartName} tile` });
    const filters = pane.getByRole('region', { name: 'Dashboard filters' });
    await expect(countOf(items)).toHaveText(total, { timeout: 20_000 });

    // A click on the first status's bar filters order items through their order.
    const bars = chartTile.locator('.recharts-bar-rectangle');
    await expect(bars).toHaveCount(statuses.length, { timeout: 20_000 });
    await bars.nth(0).click();
    await expect(countOf(items)).toHaveText(first);
    await expect(filters.getByText(`Status: ${statuses[0]}`)).toBeVisible();
    expect(sent.some((body) => body.includes(`{"status":{"_eq":"${statuses[0]}"}}`))).toBe(true);
    // Products has no link to orders: unfiltered, and it says so.
    await expect(products.getByText('Not affected by: Status')).toBeVisible();
    // The chart clicked keeps all its bars.
    await expect(bars).toHaveCount(statuses.length);

    // Ctrl-click adds the second status.
    await bars.nth(1).click({ modifiers: ['Control'] });
    await expect(countOf(items)).toHaveText(firstTwo);
    expect(sent.some((body) => body.includes(`"_in":["${statuses[0]}","${statuses[1]}"]`))).toBe(true);
    // A plain click on the first goes back to it alone.
    await bars.nth(0).click();
    await expect(countOf(items)).toHaveText(first);

    // The date slicer narrows to Q2 2025 on top of the status.
    const slicer = page.getByRole('group', { name: 'Ordered At range' });
    await slicer.getByLabel('Ordered At from').fill('2025-04-01');
    await slicer.getByLabel('Ordered At to').fill('2025-06-30');
    await expect(countOf(items)).toHaveText(firstInQ2);
    await expect(filters.getByText('Ordered At: 2025-04-01 to 2025-06-30')).toBeVisible();

    await filters.getByRole('button', { name: 'Clear all filters' }).click();
    await expect(countOf(items)).toHaveText(total);
    await expect(filters.getByText('None: every tile shows all its rows.')).toBeVisible();
    await expect(slicer.getByLabel('Ordered At from')).toHaveValue('');
  });
});
