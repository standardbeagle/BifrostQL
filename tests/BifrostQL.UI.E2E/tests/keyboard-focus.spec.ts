import { test, expect, Page } from '@playwright/test';
import { runQuickstart, openTable, openEditRow, dataRows, gridSettled } from './helpers';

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
    await expect.poll(() => activeSummary(page)).toBe('tr[]');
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
    await expect(row).toHaveAttribute('aria-keyshortcuts', /E Delete/);
  });
});
