import { test, expect } from '@playwright/test';
import { runQuickstart, openTable, dataRows, cell, gridSettled, reconnectReadOnly } from './helpers';

/**
 * G-05: a connection that cannot write was offered Add, Edit and Delete, and
 * learned otherwise only when Save failed. The server now reads the login's
 * grants at model load (here: a SQLite file opened `Mode=ReadOnly`), and the
 * grid says read-only up front, with every write control gone or disabled.
 */
test.describe('A read-only connection', () => {
  test.beforeEach(async ({ page }) => {
    await runQuickstart(page, 'Blog');
  });

  test('the same table offers every write on a writable connection', async ({ page }) => {
    // Control for the read-only test below: same database, same table.
    await openTable(page, 'posts');
    await expect(page.getByTestId('table-access-notice')).toHaveCount(0);
    const add = page.getByRole('button', { name: 'Add', exact: true });
    await expect(add).not.toHaveAttribute('aria-disabled');
    await dataRows(page).first().hover();
    await expect(page.locator('button[aria-label="Edit row"]').first()).toBeVisible();
    await expect(page.locator('button[aria-label="Delete row"]').first()).toBeVisible();
  });

  test('says read-only and offers no write on any table', async ({ page }) => {
    await reconnectReadOnly(page);
    await openTable(page, 'posts');

    const notice = page.getByTestId('table-access-notice');
    await expect(notice).toHaveText("Read-only: your login can't change this table.");
    await expect(notice).toHaveAttribute('role', 'note');

    // Add stays in place, reachable by keyboard, and says why it does nothing.
    const add = page.getByRole('button', { name: 'Add', exact: true });
    await expect(add).toHaveAttribute('aria-disabled', 'true');
    await expect(add).toHaveAccessibleDescription("Your login can't add rows to this table.");
    await add.focus();
    await expect(add).toBeFocused();
    await add.press('Enter');
    await expect(page.locator('[role=dialog][data-slot=dialog-content]')).toHaveCount(0);

    // No row actions, no row selection, no inline editor.
    const first = dataRows(page).first();
    await first.hover();
    await expect(page.locator('button[aria-label="Edit row"]')).toHaveCount(0);
    await expect(page.locator('button[aria-label="Delete row"]')).toHaveCount(0);
    await expect(first.getByRole('checkbox')).toHaveCount(0);
    await cell(first, 'title').dblclick();
    await expect(page.getByRole('textbox', { name: 'Edit cell value' })).toHaveCount(0);

    // Reading stays whole: Copy row, header sort and Go to record are still offered.
    await first.hover();
    await expect(page.getByRole('button', { name: 'Copy row' }).first()).toBeVisible();
    const status = page.getByRole('grid', { name: 'Posts' }).locator('thead th').filter({ has: page.getByRole('button', { name: 'Status column actions' }) });
    await status.getByRole('button', { name: /^Status/ }).first().click();
    await expect(status).toHaveAttribute('aria-sort', 'ascending');
    await gridSettled(page);
    await expect(page.getByRole('button', { name: 'Go to record' })).toBeVisible();

    // Every table, not just the first one opened.
    await openTable(page, 'comments');
    await expect(page.getByTestId('table-access-notice')).toHaveText("Read-only: your login can't change this table.");
  });

  // The disabled Add kept its blue fill and only its label dimmed, so it read
  // as enabled (desktop-ui film). Disabled, it takes the muted surface instead
  // of the primary fill, hovered or not, in both themes.
  for (const scheme of ['dark', 'light'] as const) {
    test(`a disabled Add does not keep the primary fill (${scheme})`, async ({ page }) => {
      await page.emulateMedia({ colorScheme: scheme });
      await openTable(page, 'posts');
      const add = page.getByRole('button', { name: 'Add', exact: true });
      const fill = () => add.evaluate((el) => getComputedStyle(el).backgroundColor);
      // Control: enabled, Add is painted with the primary fill.
      const primary = await fill();
      const muted = await add.evaluate((el) => {
        const probe = document.createElement('span');
        probe.style.background = 'var(--ui-muted)';
        el.parentElement!.appendChild(probe);
        const color = getComputedStyle(probe).backgroundColor;
        probe.remove();
        return color;
      });
      expect(primary).not.toBe(muted);

      await reconnectReadOnly(page);
      await openTable(page, 'posts');
      await expect(add).toHaveAttribute('aria-disabled', 'true');
      expect(await fill()).toBe(muted);
      await add.hover();
      expect(await fill()).toBe(muted);
    });
  }
});
