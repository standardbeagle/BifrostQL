import { test, expect, Page } from '@playwright/test';
import { runQuickstart, openTable, dataGrid, dataRows, cell } from './helpers';

/**
 * Staged inline grid edits live only in edit-db's Editor until Save all. The
 * desktop shell drops that Editor on Disconnect and About, and remounts it on a
 * transport toggle, so each of those asks first while edits are staged (the
 * leftover halves of UI-003 and UI-051). Before the fix, Disconnect went
 * straight to Welcome and the toggle silently reset the grid.
 */
async function stageTitleEdit(page: Page, text: string): Promise<void> {
  await openTable(page, 'posts');
  const title = cell(dataRows(page).first(), 'title');
  await title.dblclick();
  const editor = page.getByRole('textbox', { name: 'Edit cell value' });
  await expect(editor).toBeFocused();
  await editor.fill(text);
  await editor.press('Enter');
  await expect(page.getByText('1 unsaved row')).toBeVisible();
  await expect(title).toContainText(text);
}

test.describe('Staged grid edits and the shell', () => {
  test.beforeEach(async ({ page }) => {
    await runQuickstart(page, 'Blog');
  });

  test('Disconnect asks while grid edits are staged, and Cancel keeps them', async ({ page }) => {
    await stageTitleEdit(page, 'Staged before disconnect');

    await page.getByRole('button', { name: 'Disconnect', exact: true }).click();
    const dialog = page.getByRole('dialog', { name: 'Discard unsaved work?' });
    await expect(dialog).toBeVisible();
    await expect(dialog).toContainText('staged grid edits');
    await dialog.getByRole('button', { name: 'Cancel' }).click();
    await expect(dialog).toBeHidden();
    await expect(page.getByText('1 unsaved row')).toBeVisible();
    await expect(page.getByText('Try it now')).toHaveCount(0);
  });

  test('the transport toggle asks before it remounts the grid, and Cancel keeps the edits and the mode', async ({ page }) => {
    await stageTitleEdit(page, 'Staged before toggle');
    const toggle = page.locator('button.bifrost-header__toggle');
    const mode = (await toggle.innerText()).trim();

    await toggle.click();
    const dialog = page.getByRole('dialog', { name: 'Discard unsaved work?' });
    await expect(dialog).toBeVisible();
    await expect(dialog).toContainText('staged grid edits');
    await dialog.getByRole('button', { name: 'Cancel' }).click();
    await expect(dialog).toBeHidden();
    await expect(toggle).toHaveText(mode);
    await expect(page.getByText('1 unsaved row')).toBeVisible();
    await expect(cell(dataRows(page).first(), 'title')).toContainText('Staged before toggle');

    // Confirmed: the mode switches and the remounted grid starts clean.
    await toggle.click();
    await page.getByRole('dialog', { name: 'Discard unsaved work?' })
      .getByRole('button', { name: 'Discard and switch transport' }).click();
    await expect(toggle).not.toHaveText(mode);
    await expect(page.getByText(/unsaved rows?$/)).toHaveCount(0);
  });

  // UI-053 (the grid is one Tab stop, focus returns to the cell) meets the
  // data-entry paths (UI-003 confirm, UI-004 refused value): neither may drop
  // focus to <body> or strand it in a closed editor.
  test('a keyboard inline edit: a refused value keeps the editor, Escape and Enter return to the cell', async ({ page }) => {
    await openTable(page, 'posts');
    const title = cell(dataRows(page).first(), 'title');
    await title.focus();
    await page.keyboard.press('F2');
    const editor = page.getByRole('textbox', { name: 'Edit cell value' });
    await expect(editor).toBeFocused();

    // Refused: title is NOT NULL. The editor stays open and focused, with the reason.
    await editor.fill('');
    await editor.press('Enter');
    await expect(editor).toBeFocused();
    await expect(editor).toHaveAttribute('aria-invalid', 'true');
    await expect(page.getByText('1 unsaved row')).toHaveCount(0);

    // Escape cancels back to the cell, and arrows still move between cells.
    await editor.press('Escape');
    await expect(editor).toHaveCount(0);
    await expect(title).toBeFocused();
    await page.keyboard.press('ArrowDown');
    await expect(cell(dataRows(page).nth(1), 'title')).toBeFocused();
    await page.keyboard.press('ArrowUp');
    await expect(title).toBeFocused();

    // A valid value stages and returns focus to the same cell.
    await page.keyboard.press('F2');
    await expect(editor).toBeFocused();
    await editor.fill('Typed from the keyboard');
    await editor.press('Enter');
    await expect(page.getByText('1 unsaved row')).toBeVisible();
    await expect(title).toBeFocused();
    await expect(title).toHaveAttribute('tabindex', '0');

    // Leaving the table asks; Keep editing leaves the edit and the grid intact.
    await page.locator('a.plain-link[href="/authors"]').first().click();
    const confirm = page.getByRole('alertdialog', { name: 'Discard unsaved changes?' })
      .or(page.getByRole('dialog', { name: 'Discard unsaved changes?' }));
    await expect(confirm).toBeVisible();
    await confirm.getByRole('button', { name: 'Keep editing' }).click();
    await expect(confirm).toBeHidden();
    await expect(page.getByText('1 unsaved row')).toBeVisible();
    await expect.poll(() => page.evaluate(() => document.activeElement !== document.body)).toBe(true);
    await expect(dataGrid(page).locator('td[tabindex="0"]')).toHaveCount(1);
  });
});
