import { test, expect, Page } from '@playwright/test';
import { runQuickstart, openTable, dataGrid, dataRows, gridSettled, selectOption, sqlRows, reconnectReadOnly } from './helpers';

/**
 * Filter chips (G-03): every filter that hides rows shows as a chip above the
 * grid — header column filters, the quick search, and the scope of a drill
 * down — with a remove button per chip, keyboard focus that follows the
 * removal, and the new row count read out in a live region.
 */

const chips = (page: Page) => page.getByRole('list', { name: 'Active filters' });

async function quickSearch(page: Page, column: RegExp, term: string): Promise<void> {
  const tools = page.getByRole('region', { name: 'Table tools' });
  await selectOption(page, tools.locator('[data-slot="select-trigger"]').first(), column);
  await tools.locator('input[type="search"]').fill(term);
  await tools.locator('input[type="search"]').press('Enter');
  await gridSettled(page);
}

/** Picks the first author in the Author column's header filter; returns its name. */
async function filterByFirstAuthor(page: Page): Promise<string> {
  await page.getByRole('button', { name: /^Author.* column actions$/ }).click();
  // By keyboard: a pointer path from the Filter item to the picker can leave
  // the submenu and close it before the picker opens.
  await page.getByRole('menuitem', { name: 'Filter' }).press('ArrowRight');
  const picker = page.getByRole('menu').last().getByRole('combobox');
  await picker.focus();
  await picker.press('Enter');
  const option = page.getByRole('option').nth(1);
  const name = (await option.textContent())!.trim();
  await option.click();
  // Escape closes the submenu, then the column menu.
  await expect(async () => {
    if (await page.getByRole('menu').count() > 0) await page.keyboard.press('Escape');
    await expect(page.getByRole('menu')).toHaveCount(0, { timeout: 500 });
  }).toPass({ timeout: 5_000 });
  await gridSettled(page);
  return name;
}

test.describe('Filter chips', () => {
  test.beforeEach(async ({ page }) => {
    await runQuickstart(page, 'Blog');
  });

  test('header filter and quick search each get a removable chip; focus and the row count follow a removal', async ({ page }) => {
    await openTable(page, 'posts');
    await expect(chips(page)).toHaveCount(0);

    const author = await filterByFirstAuthor(page);
    await quickSearch(page, /^title$/i, 'e');

    // One chip per filter, by display label, the FK value shown by its row's label.
    await expect(chips(page).getByRole('listitem')).toHaveCount(2);
    const authorRemove = page.getByRole('button', { name: new RegExp(`^Remove filter: Author.* is ${author}$`) });
    const searchRemove = page.getByRole('button', { name: 'Remove filter: Title contains e' });
    await expect(authorRemove).toBeVisible();
    await expect(searchRemove).toBeVisible();

    // The chip's text opens that column's filter editor.
    const authorEdit = page.getByRole('button', { name: new RegExp(`^Edit filter: Author.* is ${author}$`) });
    await authorEdit.click();
    const editor = page.getByRole('dialog', { name: /^Filter Author/ });
    await expect(editor.getByRole('combobox')).toHaveText(author);
    await page.keyboard.press('Escape');
    await expect(editor).toHaveCount(0);
    // Focus goes back to the chip just after the editor is gone. Without this
    // wait it can leave the remove button again, and Enter reopens the editor.
    await expect(authorEdit).toBeFocused();

    // Removing the first chip by keyboard moves focus to the next chip and
    // reads the new count: the posts the quick search alone matches.
    const [{ n }] = await sqlRows(page, `SELECT COUNT(*) AS n FROM posts WHERE title LIKE '%e%'`);
    await authorRemove.focus();
    await page.keyboard.press('Enter');
    // The grid's live region (the notice it shows for a few seconds).
    await expect(page.getByTestId('grid-notice'))
      .toHaveText(`Filter removed. ${Number(n).toLocaleString('en-US')} ${Number(n) === 1 ? 'row' : 'rows'}.`);
    await expect(searchRemove).toBeFocused();
    await expect(page).not.toHaveURL(/[?&]cf=/);

    // The last chip: focus lands in the grid, and the search box empties.
    await page.keyboard.press('Enter');
    await expect(chips(page)).toHaveCount(0);
    await expect.poll(() => dataGrid(page).evaluate((grid) => grid.contains(document.activeElement))).toBe(true);
    await expect(page.getByRole('region', { name: 'Table tools' }).locator('input[type="search"]')).toHaveValue('');
    await expect(page).not.toHaveURL(/[?&]filter=/);
  });

  // Chips, multi-sort and the read-only notice landed separately; together
  // they crowd one header and one toolbar. A filtered column that is the
  // second sort key read "Ti…" at the default width, the chip's own button was
  // 20 px tall, and the quick search's Clear button was cut off under Home
  // (640 px) or past the window's edge (375 px).
  test('with filters, two sort keys and the read-only notice, labels, targets and Clear stay whole', async ({ page }) => {
    await reconnectReadOnly(page);
    await openTable(page, 'posts');
    await expect(page.getByTestId('table-access-notice')).toBeVisible();
    const head = (label: string) => dataGrid(page).locator('thead th')
      .filter({ has: page.getByRole('button', { name: `${label} column actions` }) });
    await head('Status').getByRole('button', { name: 'Status', exact: true }).click();
    await head('Title').getByRole('button', { name: 'Title', exact: true }).click({ modifiers: ['Shift'] });
    await expect(head('Title').getByTestId('sort-rank')).toHaveText('2');
    await quickSearch(page, /^title$/i, 'e');
    await page.getByRole('button', { name: 'Title column actions' }).click();
    await page.getByRole('menuitem', { name: 'Filter' }).press('ArrowRight');
    await page.getByRole('menu').last().getByPlaceholder('Filter value...').fill('a');
    await expect(async () => {
      if (await page.getByRole('menu').count() > 0) await page.keyboard.press('Escape');
      await expect(page.getByRole('menu')).toHaveCount(0, { timeout: 500 });
    }).toPass({ timeout: 5_000 });
    await gridSettled(page);
    await expect(chips(page).getByRole('listitem')).toHaveCount(2);

    // The header keeps its label beside the filter mark, the arrow and the rank.
    const label = head('Title').getByRole('button', { name: 'Title', exact: true }).locator('span').first();
    await expect(label).toHaveText('Title');
    expect(await label.evaluate((el) => el.scrollWidth - el.clientWidth), 'Title label truncated').toBeLessThanOrEqual(0);

    // Every chip control is at least a 24 px target.
    for (const button of await chips(page).getByRole('button').all()) {
      expect((await button.boundingBox())!.height, `${await button.textContent()} height`).toBeGreaterThanOrEqual(24);
    }

    // Clear is inside the window and on top at its centre, at every width.
    const clear = page.getByRole('button', { name: 'Clear filter' });
    for (const width of [1440, 768, 640, 375]) {
      await page.setViewportSize({ width, height: 800 });
      await expect(clear).toBeVisible();
      const box = (await clear.boundingBox())!;
      expect(box.x + box.width, `Clear's right edge at ${width}px`).toBeLessThanOrEqual(width + 0.5);
      const onTop = await clear.evaluate((el) => {
        const r = el.getBoundingClientRect();
        // Both halves: Home covered Clear's right half at 640 px.
        return [r.left + r.width * 0.25, r.left + r.width * 0.75].every((x) => {
          const hit = document.elementFromPoint(x, r.top + r.height / 2);
          return hit !== null && el.contains(hit);
        });
      });
      expect(onTop, `Clear is uncovered at ${width}px`).toBe(true);
    }
  });

  test('Clear all removes the header filter and the quick search together', async ({ page }) => {
    await openTable(page, 'posts');
    const all = await dataRows(page).count();
    await filterByFirstAuthor(page);
    await quickSearch(page, /^title$/i, 'e');
    await expect(chips(page).getByRole('listitem')).toHaveCount(2);

    await page.getByRole('button', { name: 'Clear all' }).click();
    await gridSettled(page);
    await expect(chips(page)).toHaveCount(0);
    await expect(page).not.toHaveURL(/[?&](cf|filter)=/);
    await expect.poll(() => dataRows(page).count()).toBe(all);
  });

  test('a drill-down shows its scope as a chip; removing it opens the whole table', async ({ page }) => {
    await openTable(page, 'authors');
    const first = dataRows(page).first();
    const authorName = (await first.locator('td[data-col-id="name"]').textContent())!.trim();
    await first.locator('a[href*="/posts/from/authors/"]').click();
    await gridSettled(page);

    const scopeRemove = page.getByRole('button', { name: new RegExp(`^Remove filter: Author.* is ${authorName}$`) });
    await expect(scopeRemove).toBeVisible();
    const authorId = new URL(page.url()).pathname.split('/').at(-1);
    const [{ mine }] = await sqlRows(page, `SELECT COUNT(*) AS mine FROM posts WHERE author_id = ${Number(authorId)}`);
    await expect(dataGrid(page)).toHaveAttribute('aria-rowcount', String(Number(mine) + 1));
    // The scope is where the grid is, not an editable filter: no Clear all for it alone.
    await expect(page.getByRole('button', { name: 'Clear all' })).toHaveCount(0);

    await scopeRemove.click();
    await expect(page).toHaveURL(/\/posts(\?|$)/);
    await gridSettled(page);
    await expect(chips(page)).toHaveCount(0);
    const [{ n }] = await sqlRows(page, 'SELECT COUNT(*) AS n FROM posts');
    expect(Number(n)).toBeGreaterThan(Number(mine));
    await expect(dataGrid(page)).toHaveAttribute('aria-rowcount', String(Number(n) + 1));
  });
});
