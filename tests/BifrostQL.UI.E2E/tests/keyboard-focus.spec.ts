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

  // R1-18: the skip link was the 13th Tab stop, behind the header's profile,
  // transport, About, Disconnect and nine pane buttons.
  test('the skip link is the first Tab stop and moves focus to the grid region', async ({ page }) => {
    await openTable(page, 'posts');
    // Start Tab from the top of the page. blur() alone leaves Chromium's
    // sequential-focus starting point where focus was, so the next Tab would
    // continue from there; focusing a throwaway element at the start of <body>
    // moves the starting point to the document's start.
    await page.evaluate(() => {
      const start = document.createElement('span');
      start.tabIndex = -1;
      start.id = 'tab-start';
      document.body.prepend(start);
      start.focus();
    });
    await page.keyboard.press('Tab');
    await page.evaluate(() => document.getElementById('tab-start')?.remove());
    const skip = page.getByRole('link', { name: 'Skip to table data' });
    await expect(skip).toBeFocused();
    await expect(skip).toBeVisible();
    // One skip link: edit-db's own is off inside the desktop shell.
    await expect(page.getByRole('link', { name: /^Skip to/ })).toHaveCount(1);
    await page.keyboard.press('Enter');
    await expect.poll(() => activeSummary(page)).toBe('main#edit-db-main[]');
  });

  test('on another pane the skip link goes to that pane', async ({ page }) => {
    await page.getByRole('button', { name: 'Reports', exact: true }).click();
    const skip = page.getByRole('link', { name: 'Skip to main content' });
    await skip.focus();
    await page.keyboard.press('Enter');
    await expect.poll(() => page.evaluate(() => {
      const a = document.activeElement;
      return a?.tagName === 'MAIN' && !a.closest('[hidden]') && !!a.closest('[data-pane="reports"]');
    })).toBe(true);
  });

  // R1-18: every sidebar table was a link plus an "Actions for X" button, so
  // quick search to the first grid cell took 27 Tabs on the Blog database.
  test('the table list is one Tab stop between quick search and the grid', async ({ page }) => {
    await openTable(page, 'posts');
    await page.getByRole('searchbox', { name: 'Search Title', exact: true }).focus();
    const grid = dataGrid(page);
    let tabs = 0;
    let listStops = 0;
    while (tabs < 60 && !(await grid.evaluate((t) => t.contains(document.activeElement)))) {
      await page.keyboard.press('Tab');
      tabs++;
      if (await page.evaluate(() => !!document.activeElement?.closest('nav[aria-label="Tables"] [data-rove-key], nav[aria-label="Tables"] [data-rove-actions]'))) listStops++;
    }
    expect(listStops).toBe(1);
    expect(tabs).toBeLessThan(27);
    // Arrows move through the list from its stop.
    const nav = page.getByRole('navigation', { name: 'Tables' });
    const current = nav.locator('a[aria-current="page"]');
    await current.focus();
    await page.keyboard.press('ArrowDown');
    await expect(current).not.toBeFocused();
    await expect.poll(() => page.evaluate(() => document.activeElement?.closest('nav')?.getAttribute('aria-label'))).toBe('Tables');
  });

  // R2-22: Go to record, Refresh, Visualize, Export, Stacked, Group by and
  // Columns were seven Tab stops: 13 Tabs from the quick search to the grid.
  test('the grid toolbar is one Tab stop between quick search and the grid', async ({ page }) => {
    await openTable(page, 'posts');
    await page.getByRole('searchbox', { name: 'Search Title', exact: true }).focus();
    const grid = dataGrid(page);
    const toolbar = page.getByRole('toolbar', { name: 'Grid tools' });
    let tabs = 0;
    let toolbarStops = 0;
    while (tabs < 30 && !(await grid.evaluate((t) => t.contains(document.activeElement)))) {
      await page.keyboard.press('Tab');
      tabs++;
      if (await toolbar.count() && await toolbar.evaluate((t) => t.contains(document.activeElement))) toolbarStops++;
    }
    // Filter, Home, Add, the table search, the table list, the list's resize
    // handle, the toolbar, then the grid (it was 14: each grid tool a stop).
    expect(tabs).toBeLessThanOrEqual(8);
    expect(toolbarStops).toBe(1);
    // Arrows walk the toolbar; Shift+Tab from the grid comes back to where it was left.
    await toolbar.getByRole('button', { name: 'Go to record' }).focus();
    await page.keyboard.press('ArrowRight');
    await expect(toolbar.getByRole('button', { name: 'Refresh rows' })).toBeFocused();
    await page.keyboard.press('Tab');
    await expect.poll(() => grid.evaluate((t) => t.contains(document.activeElement))).toBe(true);
    await page.keyboard.press('Shift+Tab');
    await expect(toolbar.getByRole('button', { name: 'Refresh rows' })).toBeFocused();
  });

  // R1-17: the grid had no accessible name.
  test('the grid is named for its table', async ({ page }) => {
    await openTable(page, 'posts');
    await expect(page.getByRole('grid', { name: 'Posts' })).toBeVisible();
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

// A cold server takes seconds to answer the editor's first GraphQL requests,
// and the editor mounts its main only once the schema has loaded. The shell
// stopped looking for that main after 60 animation frames (about a second),
// so the first spec of a cold run found focus on <body>.
test('a slow schema still puts focus in the editor after connecting', async ({ page }) => {
  await page.route('**/graphql', async (route) => {
    await new Promise((resolve) => setTimeout(resolve, 3_000));
    await route.fallback();
  });
  await runQuickstart(page, 'Blog');
  await expect.poll(() => activeSummary(page), { timeout: 15_000 }).toBe('main#edit-db-main[]');
  await page.unrouteAll({ behavior: 'ignoreErrors' });
});
