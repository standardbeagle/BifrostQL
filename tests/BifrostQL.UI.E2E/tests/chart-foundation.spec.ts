import { test, expect, Page } from '@playwright/test';
import { cell, dataRows, runQuickstart, sqlRows } from './helpers';

/**
 * The chart foundation: the chart palette (theme tokens, a colour per pie
 * slice) and the chart's data table, which is also the keyboard route to a
 * category's rows. Every number is checked against SQL over the same data.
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

/** WCAG relative-luminance contrast of two `rgb(r, g, b)` colours. */
function contrast(a: string, b: string): number {
  const lum = (rgb: string) => {
    const [r, g, bl] = (rgb.match(/\d+(\.\d+)?/g) ?? []).slice(0, 3).map(Number).map((c) => c / 255)
      .map((c) => (c <= 0.03928 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4));
    return 0.2126 * r + 0.7152 * g + 0.0722 * bl;
  };
  const [x, y] = [lum(a), lum(b)].sort((p, q) => q - p);
  return (x + 0.05) / (y + 0.05);
}

for (const theme of ['dark', 'light'] as const) {
  test.describe(`Chart palette, ${theme} theme (E-commerce)`, () => {
    test.use({ colorScheme: theme });

    test('a pie paints each status its own colour, each 3:1 against the chart', async ({ page }) => {
      await runQuickstart(page, 'E-commerce');
      await expect(page.locator('html')).toHaveClass(new RegExp(`(^|\\s)${theme}(\\s|$)`));
      const statuses = await sqlRows(page, 'SELECT status, COUNT(*) AS n FROM orders GROUP BY status ORDER BY status');
      expect(statuses.length).toBeGreaterThan(1);
      expect(statuses.length).toBeLessThanOrEqual(8);

      const chart = await openCharts(page);
      await chart.getByLabel('Chart type').selectOption('pie');
      const preview = chart.locator('.bifrost-chart-preview');
      const sectors = preview.locator('path.recharts-sector');
      await expect(sectors).toHaveCount(statuses.length, { timeout: 20_000 });
      // One query and read inside the page, never a locator's evaluateAll: while
      // the pie sweeps in, recharts replaces the slice <path>s, and evaluateAll
      // could hand its function paths already detached (measured:
      // isConnected false, no ownerSVGElement), whose computed fill is "" for
      // every slice: "Expected 6, Received 1", intermittently, since 75a800f3d.
      // Every attached slice had its own colour at every sample, so no user saw
      // a single-colour pie.
      const fills = await preview.evaluate((el) => [...el.querySelectorAll('path.recharts-sector')].map((path) => getComputedStyle(path).fill));
      expect(fills).toHaveLength(statuses.length);
      // The pie painted every slice the same colour before.
      expect(new Set(fills).size).toBe(statuses.length);
      const background = await preview.evaluate((el) => getComputedStyle(el).backgroundColor);
      for (const fill of fills) expect(contrast(fill, background), `${fill} on ${background}`).toBeGreaterThanOrEqual(3);
    });
  });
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

  test('groups dates by the chosen quarter and counts distinct customers, as SQL does', async ({ page }) => {
    // Three quarters of 2025, by order id: each quarter's count and distinct customers come from SQL.
    await sqlRows(page, `UPDATE orders SET ordered_at = CASE order_id % 3
      WHEN 0 THEN '2025-02-10 10:00:00' WHEN 1 THEN '2025-05-20 09:30:00' ELSE '2025-08-01 12:00:00' END`);
    const expected = await sqlRows(page, `SELECT CASE order_id % 3 WHEN 0 THEN 'Q1 2025' WHEN 1 THEN 'Q2 2025' ELSE 'Q3 2025' END AS quarter,
      COUNT(*) AS n, COUNT(DISTINCT customer_id) AS customers FROM orders GROUP BY order_id % 3 ORDER BY order_id % 3`);
    expect(expected.map((row) => row.quarter)).toEqual(['Q1 2025', 'Q2 2025', 'Q3 2025']);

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
    const grain = chart.getByLabel('Date grain');
    await expect(grain).toBeVisible({ timeout: 20_000 });
    await grain.selectOption('quarter');
    await chart.getByLabel('Measure operation').selectOption('countDistinct');
    await chart.getByLabel('Measure column').selectOption('customer_id');
    await chart.getByRole('button', { name: 'Add measure' }).click();
    await chart.getByRole('button', { name: 'Data table' }).click();

    const table = chart.getByRole('table', { name: 'Untitled chart' });
    await expect(table.getByRole('columnheader')).toHaveText([/^Ordered At/, /^Distinct count of Customer I[Dd]$/, 'Count', 'Rows']);
    const rows = table.locator('tbody tr');
    await expect(rows).toHaveCount(3, { timeout: 20_000 });
    for (const [index, row] of expected.entries()) {
      await expect(rows.nth(index).getByRole('rowheader')).toHaveText(String(row.quarter));
      await expect(rows.nth(index).getByRole('cell').nth(0)).toHaveText(String(row.customers));
      await expect(rows.nth(index).getByRole('cell').nth(1)).toHaveText(String(row.n));
    }
    // The server bucketed and counted: the request named the grain and the distinct count.
    expect(sent.some((body) => /grain: quarter/.test(body) && /_countDistinct \{ customer_id \}/.test(body))).toBe(true);
  });
});
