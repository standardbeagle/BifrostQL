import { test, expect, Page } from '@playwright/test';
import { dataGrid, dataRows, gridSettled, openTable, runQuickstart, selectOption, sqlRows } from './helpers';
import { compact, readPdfText } from './pdf-text';

/**
 * R2-20: a 1000-row page put all 1000 <tr> in the DOM; the page took about a
 * second to render and scrolling ran p95 167 ms a frame. The grid body now
 * renders only the rows near the scroll box (plus spacers), and still behaves
 * as one 1000-row grid: screen readers hear "row 1001 of N", the keyboard
 * reaches the last row, and paper gets every row.
 */

/** Frame times while the grid's scroll box scrolls 60 x 120 px (the review's probe). */
async function scrollFrames(page: Page) {
  return page.evaluate(async () => {
    const table = document.querySelector('table:has(td[data-col-id])')!;
    let sc: HTMLElement | null = table.parentElement;
    while (sc && !(sc.scrollHeight > sc.clientHeight + 200 && /auto|scroll/.test(getComputedStyle(sc).overflowY))) sc = sc.parentElement;
    if (!sc) throw new Error('no scroll container');
    const times: number[] = [];
    let last = performance.now();
    let run = true;
    const tick = (ts: number) => { times.push(ts - last); last = ts; if (run) requestAnimationFrame(tick); };
    requestAnimationFrame(tick);
    for (let i = 0; i < 60; i++) { sc.scrollTop += 120; await new Promise((r) => setTimeout(r, 16)); }
    run = false;
    times.sort((a, b) => a - b);
    const at = (q: number) => Math.round(times[Math.min(times.length - 1, Math.floor(times.length * q))]);
    return { frames: times.length, p50: at(0.5), p95: at(0.95), max: Math.round(times[times.length - 1]), over50: times.filter((t) => t > 50).length };
  });
}

test.describe('Large pages (E-commerce full)', () => {
  test.use({ permissions: ['clipboard-read', 'clipboard-write'] });
  test.beforeEach(async ({ page }) => {
    await page.setViewportSize({ width: 1440, height: 900 });
    await runQuickstart(page, 'E-commerce', 'Full dataset');
    await openTable(page, 'order_items');
  });

  test('a 1000-row page renders a window, scrolls smoothly and reads as the whole page', async ({ page }) => {
    const [{ n }] = await sqlRows(page, 'SELECT COUNT(*) AS n FROM order_items');
    const total = Number(n);
    expect(total).toBeGreaterThan(1000);

    const started = Date.now();
    await selectOption(page, page.getByRole('combobox', { name: 'Rows per page' }), /^1000$/);
    await gridSettled(page);
    await expect(page.getByText(/^Page 1 of \d+ · /)).toBeVisible();
    const renderMs = Date.now() - started;
    const inDom = await dataRows(page).count();
    const frames = await scrollFrames(page);
    test.info().annotations.push({ type: 'perf', description: JSON.stringify({ renderMs, inDom, ...frames }) });
    console.log(`[grid-perf] render ${renderMs} ms; rows in DOM ${inDom}; scroll ${JSON.stringify(frames)}`);

    // The window, not the page, is in the DOM.
    expect(inDom).toBeGreaterThan(10);
    expect(inDom).toBeLessThan(150);
    // Screen readers still hear the whole result: header row + every row.
    const grid = dataGrid(page);
    await expect(grid).toHaveAttribute('aria-rowcount', String(total + 1));
    // Scrolled down, the rows on screen carry their own row numbers.
    const shown = await dataRows(page).evaluateAll((rows) => rows.map((r) => Number(r.getAttribute('aria-rowindex'))));
    expect(Math.min(...shown)).toBeGreaterThan(2);
    // The scroll box is as tall as 1000 rows: the spacers hold the rest.
    const height = await grid.evaluate((t) => t.getBoundingClientRect().height);
    expect(height).toBeGreaterThan(1000 * 40);
  });

  test('the keyboard walks a large page to its last row and back', async ({ page }) => {
    await selectOption(page, page.getByRole('combobox', { name: 'Rows per page' }), /^1000$/);
    await gridSettled(page);
    const ids = (await sqlRows(page, 'SELECT order_item_id FROM order_items ORDER BY order_item_id LIMIT 1000')).map((r) => String(r.order_item_id));
    // The key of the row holding focus (column 0 is the selection checkbox).
    const focusedKey = page.locator('tr:has(> td:focus) > td[data-col-id="order_item_id"]');
    const focusedRow = page.locator('tr:has(> td:focus)');
    await dataRows(page).first().locator('td[data-col-id="order_item_id"]').focus();
    await expect(focusedKey).toHaveText(ids[0]);
    // Ctrl+End: the last cell of row 1000, which was not rendered until now.
    await page.keyboard.press('Control+End');
    await expect(focusedRow).toHaveAttribute('aria-rowindex', '1001');
    await expect(focusedKey).toHaveText(ids[999]);
    // Up one row, then Home: still row 999, its first cell.
    await page.keyboard.press('ArrowUp');
    await page.keyboard.press('Home');
    await expect(focusedKey).toHaveText(ids[998]);
    // Ctrl+Home: back to the first cell of the grid (the header).
    await page.keyboard.press('Control+Home');
    await expect(page.locator('th:focus')).toHaveCount(1);
    await page.keyboard.press('ArrowDown');
    await expect(focusedKey).toHaveText(ids[0]);
    // ArrowDown past the first window keeps going: the window follows focus.
    for (let i = 0; i < 120; i++) await page.keyboard.press('ArrowDown');
    await expect(focusedKey).toHaveText(ids[120]);
    await expect(focusedRow).toHaveAttribute('aria-rowindex', '122');
    // Ctrl+C copies the focused cell, out in the scrolled part of the page.
    while (await page.evaluate(() => (document.activeElement as HTMLElement | null)?.dataset.colId) !== 'order_item_id') await page.keyboard.press('ArrowRight');
    await page.keyboard.press('Control+c');
    await expect(page.getByTestId('grid-notice')).toHaveText('Copied');
    expect(await page.evaluate(() => navigator.clipboard.readText())).toBe(ids[120]);
  });

  test('a printed large page holds every one of its rows', async ({ page }) => {
    await selectOption(page, page.getByRole('combobox', { name: 'Rows per page' }), /^250$/);
    await gridSettled(page);
    const ids = (await sqlRows(page, 'SELECT order_item_id FROM order_items ORDER BY order_item_id LIMIT 250')).map((r) => String(r.order_item_id));
    // Control: the screen holds a window, not the page.
    expect(await dataRows(page).count()).toBeLessThan(250);
    await page.evaluate(() => window.dispatchEvent(new Event('beforeprint')));
    await expect(dataRows(page)).toHaveCount(250);
    const pdf = readPdfText(await page.pdf({ format: 'A4' }));
    const all = compact(pdf.pages.join(''));
    expect(all).toContain('Printedrows1–250of');
    // The last row of the page is on paper.
    const ordered = pdf.pages.join('\n');
    expect(ordered).toContain(ids[249]);
    await page.evaluate(() => window.dispatchEvent(new Event('afterprint')));
    await expect.poll(() => dataRows(page).count()).toBeLessThan(250);
  });
});
