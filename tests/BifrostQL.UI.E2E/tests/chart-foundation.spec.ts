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
      const fills = await sectors.evaluateAll((paths) => paths.map((path) => getComputedStyle(path).fill));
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
});
