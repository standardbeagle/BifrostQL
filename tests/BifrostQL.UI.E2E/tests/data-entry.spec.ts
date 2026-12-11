import { test, expect } from '@playwright/test';
import { runQuickstart, openTable, openEditRow, openAddRow, sqlRows } from './helpers';

// UI-002 / UI-008: an Add left untouched columns to guesses (false over a
// DEFAULT TRUE) and marked DEFAULT columns required. The insert now leaves a
// column the database fills out until the user gives it a value.
test.describe('Add leaves column defaults to the database (E-commerce)', () => {
  test.beforeEach(async ({ page }) => {
    await runQuickstart(page, 'E-commerce');
  });

  test('an Add with the defaulted columns untouched stores their DEFAULTs', async ({ page }) => {
    await openTable(page, 'addresses');
    const dialog = await openAddRow(page);
    const stamp = `e2e-${Date.now()}`;
    await dialog.locator('#street').fill(stamp);
    await dialog.locator('#city').fill('Springfield');
    await dialog.locator('#zip').fill('12345');
    // country (DEFAULT 'US') and type (DEFAULT 'shipping') are not required.
    await expect(dialog.locator('label[for="country"]')).not.toContainText('*');
    await dialog.getByRole('button', { name: 'Create' }).click();
    await expect(dialog).not.toBeVisible({ timeout: 10_000 });

    await expect
      .poll(async () => sqlRows(page, `SELECT country, type, is_default FROM addresses WHERE street = '${stamp}'`))
      .toEqual([{ country: 'US', type: 'shipping', is_default: 0 }]);
  });

  // H-33: Create on an empty form said "Street is required."; typing a street
  // left the message (and the red border) under the filled field, through blur,
  // until the next Create.
  test('a required-field refusal from Create goes once the field is filled', async ({ page }) => {
    await openTable(page, 'addresses');
    const dialog = await openAddRow(page);
    const street = dialog.locator('#street');
    await dialog.getByRole('button', { name: 'Create' }).click();
    await expect(street).toHaveAttribute('aria-invalid', 'true');
    await expect(dialog.getByText(/^Street is required/)).toBeVisible();

    await street.pressSequentially('abc');
    await expect(street).toHaveAttribute('aria-invalid', 'false');
    await expect(dialog.getByText(/^Street is required/)).toHaveCount(0);
    await dialog.locator('#city').focus();
    await expect(street).toHaveAttribute('aria-invalid', 'false');
    await expect(dialog.getByText(/^Street is required/)).toHaveCount(0);
  });
});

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

  // R1-03: autofill, dictation, assistive tech and fill() focus the field,
  // select its text and insert the new value in one go. The decimal field
  // swapped in its edit text after that selection, so the insert appended:
  // filling 6 over 3,480.50 stored 3480.56.
  test('filling a decimal field in one go replaces its value', async ({ page }) => {
    const [first] = await sqlRows(page, 'SELECT invoice_id FROM invoices ORDER BY invoice_id LIMIT 1');
    const id = Number(first.invoice_id);
    await sqlRows(page, `UPDATE invoices SET amount = 3480.5 WHERE invoice_id = ${id}`);

    await openTable(page, 'invoices');
    const dialog = await openEditRow(page, 0);
    const amount = dialog.locator('#amount');
    await expect(amount).toHaveValue('3,480.50');
    await amount.fill('6');
    await dialog.getByRole('button', { name: 'Save' }).click();
    await expect(dialog).not.toBeVisible({ timeout: 10_000 });

    await expect
      .poll(async () => Number((await sqlRows(page, `SELECT amount FROM invoices WHERE invoice_id = ${id}`))[0].amount))
      .toBe(6);
  });
});
