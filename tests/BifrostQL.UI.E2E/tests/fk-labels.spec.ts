import { test, expect } from '@playwright/test';
import { runQuickstart, sqlRows } from './helpers';

/**
 * T-02: pivoting rows by a foreign key listed the keys (1, 2, 3, ...) where
 * the grid shows the linked rows' labels. A pivot holds only the key, so it
 * now looks the labels up by key, as the grouped grid and charts do.
 */
test.describe('Foreign-key labels outside the grid (Blog)', () => {
  test.beforeEach(async ({ page }) => {
    await runQuickstart(page, 'Blog');
  });

  test('a pivot on a foreign key names each row and column by its label', async ({ page }) => {
    const authors = new Set((await sqlRows(page, 'SELECT name FROM authors')).map((row) => String(row.name)));
    const categories = new Set((await sqlRows(page, 'SELECT name FROM categories')).map((row) => String(row.name)));
    expect(authors.size).toBeGreaterThan(1);

    const open = page.getByRole('button', { name: 'Pivot', exact: true });
    await expect(open).toBeVisible({ timeout: 20_000 });
    await open.click();
    await page.getByLabel('Pivot table').selectOption('posts');
    await page.getByLabel('Add pivot row').selectOption('author_id');
    await page.getByLabel('Pivot columns').selectOption('category_id');
    await page.getByLabel('Pivot value column').selectOption('post_id');
    await page.getByLabel('Pivot aggregate').selectOption('count');

    const grid = page.locator('.bifrost-pivot-grid table');
    await expect(grid.locator('tbody tr').first()).toBeVisible({ timeout: 20_000 });
    const rowKeys = (await grid.locator('tbody tr td:first-child').allInnerTexts()).map((text) => text.trim());
    expect(rowKeys.length).toBeGreaterThan(1);
    for (const key of rowKeys) expect(authors, `row key "${key}"`).toContain(key.replace(/ \(#\d+\)$/, ''));
    // The key stays reachable on the cell.
    await expect(grid.locator('tbody tr td:first-child').first()).toHaveAttribute('title', /^#\d+$/);

    const headers = (await grid.locator('thead tr:nth-child(2) th').allInnerTexts()).map((text) => text.trim()).slice(1);
    const named = headers.filter((header) => header !== '(null)');
    expect(named.length).toBeGreaterThan(0);
    for (const header of named) expect(categories, `column "${header}"`).toContain(header.replace(/ \(#\d+\)$/, ''));
  });
});
