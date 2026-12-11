import { test, expect, type Page } from '@playwright/test';
import { runQuickstart, openTable, dataGrid, dataRows, cell, gridSettled, sqlRows, selectOption } from './helpers';

/**
 * The power-user pack, driven the way a person uses it: single-click and
 * multi-column header sort (G-20), copy a cell or a row (G-10), page sizes
 * above 100 and Go to page (G-08), and Go to record by key (N-04). Each
 * result is checked against the database through the SQL bridge, not only
 * against what the grid draws.
 */
test.describe('Power-user grid features (Blog)', () => {
  test.use({ permissions: ['clipboard-read', 'clipboard-write'] });

  test.beforeEach(async ({ page }) => {
    await runQuickstart(page, 'Blog');
  });

  const head = (page: Page, label: string) =>
    dataGrid(page).locator('thead th').filter({ has: page.getByRole('button', { name: `${label} column actions` }) });
  const sortButton = (page: Page, label: string) =>
    head(page, label).getByRole('button', { name: label, exact: true });
  const clipboard = (page: Page) => page.evaluate(() => navigator.clipboard.readText());
  const postIds = async (page: Page) =>
    (await dataRows(page).locator('td[data-col-id="post_id"]').allInnerTexts()).map((t) => Number(t.trim()));
  const sqlPostIds = async (page: Page, orderBy: string, limit: number, offset = 0) =>
    (await sqlRows(page, `SELECT post_id FROM posts ORDER BY ${orderBy} LIMIT ${limit} OFFSET ${offset}`)).map((r) => Number(r.post_id));

  test('a header click sorts, Shift+click adds a second key, and the server orders by both', async ({ page }) => {
    await openTable(page, 'posts');

    await sortButton(page, 'Status').click();
    await expect(head(page, 'Status')).toHaveAttribute('aria-sort', 'ascending');
    await expect.poll(() => page.url()).toContain('sort=status%3Aasc');

    await sortButton(page, 'Title').click({ modifiers: ['Shift'] });
    await expect(head(page, 'Title').getByTestId('sort-rank')).toHaveText('2');
    await expect(head(page, 'Status').getByTestId('sort-rank')).toHaveText('1');
    // One sort direction is announced: the primary key's.
    await expect(head(page, 'Status')).toHaveAttribute('aria-sort', 'ascending');
    await expect(head(page, 'Title')).not.toHaveAttribute('aria-sort', /.*/);
    await expect.poll(() => page.url()).toContain('sort=status%3Aasc%2Ctitle%3Aasc');
    await gridSettled(page);
    let shown = await postIds(page);
    expect(shown).toEqual(await sqlPostIds(page, 'status ASC, title ASC, post_id ASC', shown.length));

    // Keyboard: Shift+Enter flips the second key in place.
    await sortButton(page, 'Title').focus();
    await page.keyboard.press('Shift+Enter');
    await expect.poll(() => page.url()).toContain('sort=status%3Aasc%2Ctitle%3Adesc');
    await gridSettled(page);
    shown = await postIds(page);
    expect(shown).toEqual(await sqlPostIds(page, 'status ASC, title DESC, post_id ASC', shown.length));

    // A plain Enter makes Status the only key, one step on: descending.
    await sortButton(page, 'Status').focus();
    await page.keyboard.press('Enter');
    await expect(head(page, 'Status')).toHaveAttribute('aria-sort', 'descending');
    await expect(dataGrid(page).getByTestId('sort-rank')).toHaveCount(0);
    await expect(head(page, 'Title')).toHaveAttribute('aria-sort', 'none');

    // The column menu is still one click away, on its own button.
    await head(page, 'Title').getByRole('button', { name: 'Title column actions' }).click();
    await expect(page.getByRole('menuitem', { name: /^asc$/i })).toBeVisible();
    await page.keyboard.press('Escape');
  });

  test('Ctrl+C copies the focused cell and says Copied', async ({ page }) => {
    await openTable(page, 'posts');
    const first = dataRows(page).first();
    const postId = (await cell(first, 'post_id').innerText()).trim();
    const [{ title }] = await sqlRows(page, `SELECT title FROM posts WHERE post_id = ${postId}`);
    await cell(first, 'title').focus();
    await page.keyboard.press('Control+c');
    await expect(page.getByTestId('grid-notice')).toHaveText('Copied');
    expect(await clipboard(page)).toBe(title);
  });

  test('a row copies as an SQL INSERT that SQLite runs back into an identical row', async ({ page }) => {
    await openTable(page, 'posts');
    const first = dataRows(page).first();
    const postId = (await cell(first, 'post_id').innerText()).trim();
    await first.hover();
    await page.getByRole('button', { name: 'Copy row' }).click();
    await page.getByRole('menuitem', { name: 'Copy as SQL INSERT' }).click();
    await expect(page.getByTestId('grid-notice')).toHaveText('Copied row as SQL INSERT');
    const insert = await clipboard(page);
    expect(insert).toMatch(/^INSERT INTO "posts" \("post_id", "title", /);

    // Run it into an empty copy of the table: every value, the long content
    // included, comes back equal to the stored row. Timestamps travel in the
    // API's ISO form, so they are compared as instants.
    await sqlRows(page, 'CREATE TABLE posts_copy AS SELECT * FROM posts WHERE 0');
    await sqlRows(page, insert.replace(/^INSERT INTO "posts"/, 'INSERT INTO "posts_copy"'));
    const columns = 'post_id, title, slug, content, excerpt, status, author_id, category_id, '
      + 'datetime(published_at) AS published_at, datetime(created_at) AS created_at, datetime(updated_at) AS updated_at';
    const [original] = await sqlRows(page, `SELECT ${columns} FROM posts WHERE post_id = ${postId}`);
    const [copied] = await sqlRows(page, `SELECT ${columns} FROM posts_copy WHERE post_id = ${postId}`);
    expect(original.content).toBeTruthy();
    expect(copied).toEqual(original);
  });

  test('the row Copy menu works from the keyboard and copies JSON', async ({ page }) => {
    await openTable(page, 'posts');
    const first = dataRows(page).first();
    const postId = Number((await cell(first, 'post_id').innerText()).trim());
    await cell(first, 'title').focus();
    // The row's actions are its last cell (the grid stays one Tab stop):
    // End reaches the cell and Enter goes into it.
    await page.keyboard.press('End');
    await expect(first.locator('td[data-col-id="_actions"]')).toBeFocused();
    await page.keyboard.press('Enter');
    await expect(page.getByRole('button', { name: 'Copy row' })).toBeFocused();
    await page.keyboard.press('Enter');
    await expect(page.getByRole('menuitem', { name: 'Copy as TSV' })).toBeFocused();
    // Radix moves focus on the next tick: wait for it, as a person would.
    await page.keyboard.press('ArrowDown');
    await expect(page.getByRole('menuitem', { name: 'Copy as JSON' })).toBeFocused();
    await page.keyboard.press('Enter');
    await expect(page.getByTestId('grid-notice')).toHaveText('Copied row as JSON');
    expect(JSON.parse(await clipboard(page))).toMatchObject({ post_id: postId });
  });

  test('250 rows per page reads past 100, and Go to page lands on the right rows', async ({ page }) => {
    await openTable(page, 'comments');
    const [{ n }] = await sqlRows(page, 'SELECT COUNT(*) AS n FROM comments');
    const total = Number(n);
    expect(total).toBeGreaterThan(20);

    const rowsPerPage = page.getByRole('combobox', { name: 'Rows per page' });
    await selectOption(page, rowsPerPage, /^250$/);
    await gridSettled(page);
    await expect(dataRows(page)).toHaveCount(Math.min(250, total));
    await expect(page.getByText(/^Page 1 of 1 · /)).toBeVisible();

    await selectOption(page, rowsPerPage, /^10$/);
    await gridSettled(page);
    const pages = Math.ceil(total / 10);
    await expect(page.getByText(new RegExp(`^Page 1 of ${pages} · ${total} rows`))).toBeVisible();

    const jump = page.getByRole('textbox', { name: 'Go to page' });
    await jump.fill(String(pages + 1));
    await jump.press('Enter');
    await expect(page.getByRole('alert')).toHaveText(`Enter a page from 1 to ${pages}.`);
    await expect(jump).toBeFocused();

    await jump.fill('3');
    await jump.press('Enter');
    await expect(page.getByText(new RegExp(`^Page 3 of ${pages} · `))).toBeVisible();
    await expect(page.getByTestId('grid-notice')).toHaveText(`Page 3 of ${pages}`);
    await gridSettled(page);
    const shown = (await dataRows(page).locator('td[data-col-id="comment_id"]').allInnerTexts()).map((t) => Number(t.trim()));
    const expected = (await sqlRows(page, 'SELECT comment_id FROM comments ORDER BY comment_id LIMIT 10 OFFSET 20')).map((r) => Number(r.comment_id));
    expect(shown).toEqual(expected);
  });

  test('Ctrl+G opens a composite-key row, and a missing key says so', async ({ page }) => {
    await openTable(page, 'post_tags');
    const [{ post_id: postId, tag_id: tagId }] = await sqlRows(page, 'SELECT post_id, tag_id FROM post_tags ORDER BY post_id DESC, tag_id DESC LIMIT 1');

    await cell(dataRows(page).first(), 'post_id').focus();
    await page.keyboard.press('Control+g');
    const dialog = page.getByRole('dialog', { name: 'Go to record' });
    await expect(dialog).toBeVisible();
    await expect(dialog.getByLabel('Post ID')).toBeFocused();

    // A key no row has: the dialog says so and stays open.
    await dialog.getByLabel('Post ID').fill('99999');
    await dialog.getByLabel('Tag ID').fill(String(tagId));
    await dialog.getByLabel('Tag ID').press('Enter');
    await expect(dialog.getByRole('alert')).toHaveText(`No Post Tags row has Post ID 99999, Tag ID ${tagId}.`);

    await dialog.getByLabel('Post ID').fill(String(postId));
    await dialog.getByLabel('Tag ID').press('Enter');
    await expect(dialog).toBeHidden();
    await expect.poll(() => new URL(page.url()).pathname).toMatch(new RegExp(`/post_tags/${postId}::${tagId}$`));
    await expect(page.getByTestId('record-scope')).toContainText(`Post Tags row Post ID ${postId}, Tag ID ${tagId}`);
    await gridSettled(page);
    await expect(dataRows(page)).toHaveCount(1);

    // The toolbar button opens it too.
    await page.getByRole('button', { name: 'Go to record' }).click();
    await expect(dialog).toBeVisible();
    await page.keyboard.press('Escape');
    await expect(dialog).toBeHidden();
  });
});
