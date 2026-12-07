import { test, expect, Page } from '@playwright/test';
import { runQuickstart, openTable, dataRows, cell } from './helpers';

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
});
