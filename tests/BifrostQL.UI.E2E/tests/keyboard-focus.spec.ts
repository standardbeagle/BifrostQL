import { test, expect, Page } from '@playwright/test';
import { runQuickstart, openTable, openEditRow, dataGrid, dataRows, gridSettled } from './helpers';

/**
 * Focus never falls to <body> on the editor's main paths (UI-053, UI-055): a
 * keyboard or screen-reader user whose focus lands on <body> starts the next
 * Tab from the top of the page.
 */
async function activeSummary(page: Page): Promise<string> {
  return page.evaluate(() => {
    const el = document.activeElement;
    if (!el || el === document.body) return 'BODY';
    return `${el.tagName.toLowerCase()}${el.id ? `#${el.id}` : ''}[${el.getAttribute('aria-label') ?? el.getAttribute('role') ?? ''}]`;
  });
}

test.describe('Keyboard focus', () => {
  test.beforeEach(async ({ page }) => {
    await runQuickstart(page, 'Blog');
  });

  test('connecting puts focus in the editor, not on <body>', async ({ page }) => {
    await expect.poll(() => activeSummary(page)).not.toBe('BODY');
  });

  test('the skip link moves focus to the grid region', async ({ page }) => {
    await openTable(page, 'posts');
    const skip = page.getByRole('link', { name: 'Skip to table data' });
    await skip.focus();
    await expect(skip).toBeVisible();
    await page.keyboard.press('Enter');
    await expect.poll(() => activeSummary(page)).toBe('main#edit-db-main[]');
  });

  test('Escape from the edit dialog returns focus to the row', async ({ page }) => {
    await openTable(page, 'posts');
    const dialog = await openEditRow(page, 0);
    await page.keyboard.press('Escape');
    await expect(dialog).not.toBeVisible();
    // The grid's focus is a cell (one Tab stop, UI-053): the row's cell.
    await expect.poll(() => activeSummary(page)).toBe('td[]');
    await expect.poll(() => page.evaluate(() => (document.activeElement?.parentElement as HTMLTableRowElement | null)?.rowIndex)).toBe(1);
  });

  // UI-053: every row and every link or button in a cell was its own Tab stop,
  // so leaving the grid from its first row took a Tab per row and control.
  test('the grid is one Tab stop; arrows move between cells, Enter goes in, Escape comes out', async ({ page }) => {
    await openTable(page, 'posts');
    const grid = dataGrid(page);
    // The grid's own entry point: the first Tab stop in its first data row.
    await page.evaluate(() => {
      const row = document.querySelector('table:has(td[data-col-id]) tbody tr')!;
      const stop = row.getAttribute('tabindex') === '0' ? row : row.querySelector<HTMLElement>('[tabindex="0"], a[href], button, input');
      (stop as HTMLElement).focus();
    });
    const inGrid = () => grid.evaluate((t) => t.contains(document.activeElement));
    expect(await inGrid()).toBe(true);
    let tabs = 0;
    while (await inGrid() && tabs < 50) { await page.keyboard.press('Tab'); tabs++; }
    expect(tabs).toBe(1);

    await page.keyboard.press('Shift+Tab');
    const at = () => page.evaluate(() => {
      const el = document.activeElement as HTMLTableCellElement;
      return `${el.tagName.toLowerCase()} ${(el.parentElement as HTMLTableRowElement).rowIndex},${el.cellIndex}`;
    });
    await expect.poll(at).toBe('td 1,0');
    await page.keyboard.press('ArrowRight');
    await expect.poll(at).toBe('td 1,1');
    await page.keyboard.press('ArrowDown');
    await expect.poll(at).toBe('td 2,1');
    await page.keyboard.press('Control+Home');
    await expect.poll(at).toBe('th 0,0');
    // The header cell holds the column's controls (sort, resize): Enter goes in.
    await page.keyboard.press('Enter');
    await expect.poll(() => page.evaluate(() => {
      const el = document.activeElement!;
      return el.tagName !== 'TH' && el.closest('th') === document.querySelector('table:has(td[data-col-id]) th');
    })).toBe(true);
    await page.keyboard.press('Escape');
    await expect.poll(at).toBe('th 0,0');
  });

  test('Enter in quick search keeps focus in the search box', async ({ page }) => {
    await openTable(page, 'posts');
    // The box is named for its column ("Search Title"): it starts on the
    // table's label column (UI-012).
    const box = page.getByRole('searchbox', { name: 'Search Title', exact: true });
    // A value the default column accepts, so Enter really navigates; a value
    // it rejects never leaves the box and proves nothing.
    await box.fill('1');
    await box.press('Enter');
    await expect(page).toHaveURL(/filter=/);
    await gridSettled(page);
    await expect(box).toBeFocused();
  });

  test('rows announce their position across pages and their shortcuts', async ({ page }) => {
    await openTable(page, 'posts');
    const row = dataRows(page).first();
    await expect(row).toHaveAttribute('aria-rowindex', '2');
    await expect(row.locator('td').first()).toHaveAttribute('aria-keyshortcuts', /E Delete/);
  });
});
