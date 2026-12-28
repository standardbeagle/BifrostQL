import { test, expect, Page } from '@playwright/test';
import { runQuickstart, openTable, openAddRow, openEditRow, dataRows, cell, humanizeTableName } from './helpers';

/**
 * The editor's navigation through @standardbeagle/virtual-router: tables, the add and edit forms, the
 * header's Back, and the confirm that holds a table switch while grid edits are staged (UI-003). Before
 * the move off edit-db's own router, Back could never return to the page the editor opened on: the first
 * navigation dropped it from history, so the button greyed out after one move.
 */
async function heading(page: Page, table: string) {
  await expect(page.getByRole('heading', { name: humanizeTableName(table), level: 2 })).toBeVisible({ timeout: 10_000 });
}

test.describe('Editor navigation', () => {
  test.beforeEach(async ({ page }) => {
    await runQuickstart(page, 'Blog');
  });

  test('Back walks tables in reverse and reaches the page the editor opened on', async ({ page }) => {
    const back = page.getByRole('button', { name: 'Go back' });
    await openTable(page, 'posts');
    await expect(back).toBeEnabled();
    await openTable(page, 'authors');
    await back.click();
    await heading(page, 'posts');
    await back.click();
    // The start page, with nothing further back: the header, and its Back with it, is gone.
    await expect(page.getByRole('heading', { name: 'Select a Table', level: 2 })).toBeVisible();
    await expect(back).toHaveCount(0);
  });

  test('the add form opens over its grid and closes back to it', async ({ page }) => {
    await openTable(page, 'posts');
    const dialog = await openAddRow(page);
    await dialog.getByRole('button', { name: 'Cancel' }).click();
    await expect(dialog).toBeHidden();
    await heading(page, 'posts');
    await expect(dataRows(page).first()).toBeVisible();
  });

  test('the edit form opens for its row and closes back to the grid', async ({ page }) => {
    await openTable(page, 'posts');
    const dialog = await openEditRow(page, 0);
    await dialog.getByRole('button', { name: 'Cancel' }).click();
    await expect(dialog).toBeHidden();
    await heading(page, 'posts');
  });

  test('a table switch with staged edits asks; Keep editing stays, Discard goes', async ({ page }) => {
    await openTable(page, 'posts');
    const title = cell(dataRows(page).first(), 'title');
    await title.dblclick();
    const editor = page.getByRole('textbox', { name: 'Edit cell value' });
    await editor.fill('Staged before switching');
    await editor.press('Enter');
    await expect(page.getByText('1 unsaved row')).toBeVisible();

    await page.locator('a.plain-link[href="/authors"]').first().click();
    const confirm = page.getByRole('alertdialog').or(page.getByRole('dialog', { name: 'Discard unsaved changes?' }));
    await expect(confirm).toBeVisible();
    await confirm.getByRole('button', { name: 'Keep editing' }).click();
    await heading(page, 'posts');
    await expect(page.getByText('1 unsaved row')).toBeVisible();

    await page.locator('a.plain-link[href="/authors"]').first().click();
    await confirm.getByRole('button', { name: 'Discard' }).click();
    await heading(page, 'authors');
  });
});
