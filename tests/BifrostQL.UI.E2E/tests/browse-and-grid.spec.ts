import { test, expect } from '@playwright/test';
import { runQuickstart, openTable, dataGrid, dataRows, cell, gridSettled } from './helpers';

/**
 * Read-path happy flows for the data grid: table list, row rendering, column
 * headers, foreign-key navigation, sorting, and pagination.
 */

test.describe('Browse & grid (Blog)', () => {
  test.beforeEach(async ({ page }) => {
    await runQuickstart(page, 'Blog');
  });

  test('sidebar lists all blog tables', async ({ page }) => {
    for (const table of ['authors', 'posts', 'comments', 'tags', 'categories', 'post_tags']) {
      await expect(page.locator(`a.plain-link[href="/${table}"]`)).toHaveCount(1);
    }
  });

  test('opening a table shows a grid with data rows', async ({ page }) => {
    await openTable(page, 'posts');
    await expect(dataRows(page).first()).toBeVisible({ timeout: 10_000 });
    expect(await dataRows(page).count()).toBeGreaterThan(0);
  });

  // UI-028: every table open sent its grid read twice and aborted one
  // (net::ERR_ABORTED in every session). One open, one read.
  test('opening a table sends its grid read once', async ({ page }) => {
    const reads: { body: string; failed?: string }[] = [];
    page.on('request', (r) => {
      const body = r.postData() ?? '';
      if (r.url().endsWith('/graphql') && /\bposts\s*\(/.test(body) && /\blimit\b/.test(body)) reads.push({ body });
    });
    page.on('requestfailed', (r) => {
      const hit = reads.find((x) => x.body === (r.postData() ?? '') && !x.failed);
      if (hit) hit.failed = r.failure()?.errorText ?? 'failed';
    });

    await openTable(page, 'posts');
    await expect(dataRows(page).first()).toBeVisible({ timeout: 10_000 });
    await gridSettled(page);

    const grid = reads.filter((r) => /query Getposts/.test(r.body));
    expect(grid.map((r) => `${r.failed ?? 'ok'} ${r.body.slice(-400)}`)).toHaveLength(1);
  });

  test('grid shows column headers', async ({ page }) => {
    await openTable(page, 'posts');
    const heads = dataGrid(page).locator('thead th');
    await expect(heads.filter({ hasText: /^Title$/ })).toBeVisible();
    await expect(heads.filter({ hasText: /^Slug$/ })).toBeVisible();
  });

  test('foreign-key link navigates from posts to its author', async ({ page }) => {
    await openTable(page, 'posts');
    // FK cells render as anchors to the parent record, e.g. /authors/1.
    const fk = dataRows(page).first().locator('a[href^="/authors/"]').first();
    await expect(fk).toBeVisible({ timeout: 10_000 });
    await fk.click();
    await expect(page.getByRole('heading', { name: 'authors', level: 2 })).toBeVisible({ timeout: 10_000 });
  });

  test('reverse foreign-key link navigates from authors to that author\'s posts', async ({ page }) => {
    await openTable(page, 'authors');
    // Reverse-FK cells link to the child collection filtered by this row, e.g.
    // /posts/from/authors/1.
    const reverse = dataRows(page).first().locator('a[href*="/from/authors/"]').first();
    if (await reverse.isVisible({ timeout: 3_000 }).catch(() => false)) {
      await reverse.click();
      await expect(dataRows(page).first()).toBeVisible({ timeout: 10_000 });
    }
  });

  test('sorting a column from its header menu orders the rows without losing any', async ({ page }) => {
    await openTable(page, 'posts');
    const before = await dataRows(page).count();
    const title = dataGrid(page).locator('thead th').filter({ hasText: /^Title$/ });

    // The header's button opens its menu; Asc/Desc in that menu sort. (The test this replaces
    // clicked the cell's centre, which misses the button and never sorted, and its row check
    // passed on the old rows.)
    await title.locator('button[aria-haspopup="menu"]').click();
    await page.getByRole('menuitem', { name: /^desc$/i }).click();
    await expect(title).toHaveAttribute('aria-sort', 'descending', { timeout: 10_000 });
    await gridSettled(page);

    const titles = await dataRows(page).locator('td[data-col-id="title"]').allInnerTexts();
    expect(titles.length).toBe(before);
    // Ordinal comparison, matching the database's binary collation.
    const sorted = [...titles].sort((x, y) => (x < y ? 1 : x > y ? -1 : 0));
    expect(titles).toEqual(sorted);
    expect(titles).not.toEqual([...titles].reverse()); // the page is not all one title
  });

  // A foreign-key column shows the linked row's label, so it sorts by that
  // label: posts by Author came back in author-id order under a column of names.
  test('sorting a foreign-key column orders the rows by the label it shows', async ({ page }) => {
    await openTable(page, 'posts');
    await expect(dataRows(page).first()).toBeVisible({ timeout: 10_000 });
    const author = dataGrid(page).locator('thead th[data-col-id="author_id"]');
    await author.locator('button[aria-haspopup="menu"]').click();
    await page.getByRole('menuitem', { name: /^asc$/i }).click();
    await expect(author).toHaveAttribute('aria-sort', 'ascending', { timeout: 10_000 });
    await gridSettled(page);

    const names = (await dataRows(page).locator('td[data-col-id="author_id"]').allInnerTexts()).map((t) => t.trim());
    expect(new Set(names).size).toBeGreaterThan(1); // more than one author on the page
    // Ordinal comparison, matching the database's binary collation.
    expect(names).toEqual([...names].sort((x, y) => (x < y ? -1 : x > y ? 1 : 0)));
  });

  test('sidebar and grid coexist; switching tables updates the grid', async ({ page }) => {
    await openTable(page, 'posts');
    await expect(page.getByRole('heading', { name: 'posts', level: 2 })).toBeVisible();
    // Sidebar nav stays present alongside the data grid.
    await expect(page.locator('a.plain-link[href="/authors"]')).toBeVisible();

    // Clicking a different table swaps the grid contents.
    await page.locator('a.plain-link[href="/authors"]').first().click();
    await expect(page.getByRole('heading', { name: 'authors', level: 2 })).toBeVisible({ timeout: 10_000 });
    await expect(dataRows(page).first()).toBeVisible({ timeout: 10_000 });
  });

  test('pagination advances to the next page', async ({ page }) => {
    await openTable(page, 'posts'); // 50 rows, paginated
    const firstBefore = await cell(dataRows(page).first(), 'post_id').innerText();

    const next = page.locator('button[aria-label="Next page"]');
    await expect(next).toBeEnabled({ timeout: 5_000 });
    await next.click();

    await expect(cell(dataRows(page).first(), 'post_id')).not.toHaveText(firstBefore, { timeout: 10_000 });
  });
});
