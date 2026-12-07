import { test, expect } from '@playwright/test';
import { runQuickstart, openTable, openEditRow, sqlRows } from './helpers';

/**
 * Data-entry correctness: what the editor stores, checked in SQL rather than in
 * the grid, so a value the grid rounds or hides for display cannot mask a
 * corrupted write.
 */
test.describe('Record dialog writes what was typed (CRM)', () => {
  test.beforeEach(async ({ page }) => {
    await runQuickstart(page, 'CRM');
  });

  // UI-001: Tab selects a field's text, and the decimal field swapped in the
  // stored value on focus, collapsing the selection to a caret at the end, so
  // typing 600 appended to the old amount instead of replacing it.
  test('typing over a tabbed-into decimal field replaces its value', async ({ page }) => {
    const [first] = await sqlRows(page, 'SELECT invoice_id FROM invoices ORDER BY invoice_id LIMIT 1');
    const id = Number(first.invoice_id);
    // A stored value an appended keystroke still fits DECIMAL(7,2) for, so the
    // bug shows as a wrong stored amount (3480.56) rather than a refusal.
    await sqlRows(page, `UPDATE invoices SET amount = 3480.5 WHERE invoice_id = ${id}`);

    await openTable(page, 'invoices');
    const dialog = await openEditRow(page, 0);
    await dialog.locator('#invoice_number').focus();
    await page.keyboard.press('Tab');
    const amount = dialog.locator('#amount');
    await expect(amount).toBeFocused();
    await page.keyboard.type('6');
    await dialog.getByRole('button', { name: 'Save' }).click();
    await expect(dialog).not.toBeVisible({ timeout: 10_000 });

    await expect
      .poll(async () => Number((await sqlRows(page, `SELECT amount FROM invoices WHERE invoice_id = ${id}`))[0].amount))
      .toBe(6);
  });
});
