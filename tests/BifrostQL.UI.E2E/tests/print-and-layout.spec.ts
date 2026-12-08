import { test, expect, Page, Locator } from '@playwright/test';
import { dataRows, gridSettled, openTable, runQuickstart } from './helpers';
import { compact, readPdfText } from './pdf-text';

/**
 * Printing and visual-consistency bugs from UI review round 1, checked on the
 * real server and in Chromium's own print-to-PDF (the page box, where a page
 * counter lives, exists only on paper):
 *  - R1-07: a printed report read "Page 0 of 0" on every page;
 *  - R1-08: subtotals printed the raw key "_count.count", the NULL group an
 *    empty "country:" heading;
 *  - R1-09: the report's Print/Re-run/Export were bare text, its run time raw ISO;
 *  - R1-10: printing the grid printed the sidebar, toolbar and pager, and only
 *    the rows inside the grid's one-screen scroll box;
 *  - R1-11: dashboard tile controls sat on the title and on each other;
 *  - R1-12: the connection error banner covered the screen under it;
 *  - R1-13: self-referencing FK headers read "Parent Parent ..." and painted
 *    over the next header;
 *  - R1-14: at 375px the open table list left the grid 135px; the SQL history
 *    picker ran off the window;
 *  - R1-15: Add validated with the browser bubble, fields grouped out of order.
 */

type Box = { left: number; right: number; top: number; bottom: number };
const box = async (locator: Locator): Promise<Box> => {
  const b = (await locator.boundingBox())!;
  return { left: b.x, right: b.x + b.width, top: b.y, bottom: b.y + b.height };
};
const overlaps = (a: Box, b: Box) => a.left < b.right - 0.5 && b.left < a.right - 0.5 && a.top < b.bottom - 0.5 && b.top < a.bottom - 0.5;

async function openPane(page: Page, name: string): Promise<void> {
  const button = page.getByRole('button', { name, exact: true });
  await expect(button).toBeVisible({ timeout: 20_000 });
  await button.click();
}

test.describe('Printing (E-commerce)', () => {
  test.beforeEach(async ({ page }) => {
    await runQuickstart(page, 'E-commerce');
  });

  test('a printed report numbers its pages and labels its groups and totals', async ({ page }) => {
    await openPane(page, 'Reports');
    await page.getByRole('button', { name: 'New report' }).click();
    const editor = page.getByRole('form', { name: 'Report editor' });
    await editor.getByLabel('Report name').fill('Products by compare price');
    await editor.getByLabel('Report table').selectOption({ label: 'Products' });
    // compare_at_price is NULL on part of the seed: the NULL group's heading.
    await editor.getByLabel('Report group by').selectOption('compare_at_price');
    for (const column of ['name', 'sku', 'price']) await editor.getByRole('checkbox', { name: column, exact: true }).check();
    await editor.getByRole('button', { name: 'Save report' }).click();

    const report = page.locator('.bifrost-report');
    await expect(report.locator('tbody td').first()).toBeVisible({ timeout: 20_000 });

    // R1-09: the actions are the pane's buttons in a toolbar, and the run time
    // reads as a date, not an ISO instant.
    const actions = report.getByRole('toolbar', { name: 'Report actions' });
    for (const name of ['Print', 'Re-run report', 'Export CSV']) await expect(actions.getByRole('button', { name })).toHaveClass(/bifrost-btn/);
    await expect(report.locator('header time')).not.toHaveText(/\d{4}-\d\d-\d\dT\d\d:/);

    const pdf = readPdfText(await page.pdf({ format: 'A4' }));
    const pages = pdf.pages.map(compact);
    // Several pages, so the counter is checked on more than page 1.
    expect(pages.length).toBeGreaterThan(1);
    pages.forEach((text, index) => expect(text, `page ${index + 1}`).toContain(`Page${index + 1}of${pages.length}`));
    const all = pages.join('');
    expect(all).not.toContain('Page0of0');
    // R1-08: totals by name, and the NULL group says so.
    expect(all).not.toContain('_count');
    expect(all).toContain('subtotalCount:');
    expect(all).toContain('compare_at_price:(blank)');
    expect(all).toMatch(/TotalCount:\d+/);
    // The report alone: no shell, no actions.
    expect(all).not.toContain('Querybuilder');
    expect(all).not.toContain('ExportCSV');
  });

  test('a printed grid holds every row of its page and none of the shell', async ({ page }) => {
    await openTable(page, 'products');
    // 50 rows a page: more than the window shows, so a print clipped to the
    // grid's scroll box loses rows.
    await page.getByRole('combobox', { name: 'Rows per page' }).click();
    await page.getByRole('option', { name: '50', exact: true }).click();
    await gridSettled(page);
    await expect(dataRows(page)).toHaveCount(50, { timeout: 10_000 });
    const skus = await dataRows(page).evaluateAll((rows) =>
      rows.map((row) => row.querySelector('td[data-col-id="sku"]')?.textContent?.trim() ?? ''));
    expect(skus.filter(Boolean)).toHaveLength(50);
    // Control: the window really clips the grid (the last row is below it).
    const lastRow = await box(dataRows(page).last());
    expect(lastRow.top).toBeGreaterThan(page.viewportSize()!.height);

    const pdf = readPdfText(await page.pdf({ format: 'A4' }));
    const all = compact(pdf.pages.join(''));
    for (const sku of skus) expect(all, `row ${sku}`).toContain(compact(sku));
    expect(all).toContain('Printedrows1\u201350of');
    expect(all).toContain('Products');
    // No shell: table list, toolbar, pager, app header.
    for (const chrome of ['Searchtables', 'Visualize', 'Rowsperpage', 'Querybuilder', 'Disconnect', 'SearchConversions']) {
      expect(all, chrome).not.toContain(chrome);
    }
  });
});
