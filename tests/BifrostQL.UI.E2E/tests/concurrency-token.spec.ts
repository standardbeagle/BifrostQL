import { test, expect, Page, Locator } from '@playwright/test';
import { runQuickstart, reconnectSqlite, openTable, openEditRow, dataGrid, dataRows, cell, gridSettled, sqlRows } from './helpers';

/**
 * A table with `concurrency-token: version`, edited through the whole product. The server refuses
 * an update that leaves the token out, and the editor sent only the fields the user changed, so
 * no row of such a table could be saved. Another writer's change must be told, never overwritten.
 */
const CONFLICT = /Someone else changed/;

async function openGuardedContacts(page: Page, versionColumn = 'version INTEGER NOT NULL DEFAULT 1'): Promise<void> {
  await runQuickstart(page, 'CRM');
  await sqlRows(page, `ALTER TABLE contacts ADD COLUMN ${versionColumn}`);
  await reconnectSqlite(page);
  await page.getByRole('button', { name: 'Metadata', exact: true }).click();
  const pane = page.locator('.bifrost-metadata-pane');
  await pane.getByRole('button', { name: 'New profile' }).click();
  await pane.getByLabel('Profile name').fill('guarded-contacts');
  await pane.getByLabel('Label', { exact: true }).fill('Guarded contacts');
  await pane.getByRole('tab', { name: 'Rules' }).click();
  await pane.getByLabel('Rules, one per line').fill('main.contacts { concurrency-token: version }');
  await pane.getByRole('button', { name: 'Apply' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Apply' }).click();
  await expect(pane.getByRole('status')).toContainText('Applied "Guarded contacts"');
  await expect(page.getByLabel('Profile', { exact: true })).toHaveValue('guarded-contacts');
  await page.getByRole('button', { name: 'Data', exact: true }).click();
  await openTable(page, 'contacts');
}

const shownId = async (row: Locator, key: string) => (await cell(row, key).innerText()).trim();

async function keyColumn(page: Page): Promise<string> {
  return String((await sqlRows(page, "SELECT name FROM pragma_table_info('contacts') WHERE pk = 1"))[0].name);
}

/** Saves another first name through the record dialog of the first row. */
async function saveFirstName(page: Page, text: string): Promise<void> {
  const dialog = await openEditRow(page, 0);
  await expect(dialog.locator('#version')).toHaveCount(0);
  await dialog.locator('#first_name').fill(text);
  await dialog.getByRole('button', { name: 'Save', exact: true }).click();
  await expect(dialog).toBeHidden();
}

async function stageFirstName(page: Page, row: number, text: string): Promise<void> {
  const target = cell(dataRows(page).nth(row), 'first_name');
  await target.dblclick();
  const editor = page.getByRole('textbox', { name: 'Edit cell value' });
  await expect(editor).toBeFocused();
  await editor.fill(text);
  await editor.press('Enter');
  await expect(target).toContainText(text);
}

test('a table with a concurrency token is edited twice by dialog, cell and bulk edit, and a lost race is told', async ({ page }) => {
  await openGuardedContacts(page);
  const key = await keyColumn(page);
  const id = await shownId(dataRows(page).first(), key);
  const stored = async (rowId = id) =>
    (await sqlRows(page, `SELECT first_name, last_name, version FROM contacts WHERE ${key} = ${rowId}`))[0];

  // The record dialog, twice: the second save needs the version the first one wrote.
  for (const [name, version] of [['Dialog one', 2], ['Dialog two', 3]] as const) {
    await saveFirstName(page, name);
    await expect.poll(() => stored()).toMatchObject({ first_name: name, version });
  }

  // A cell, twice.
  for (const [name, version] of [['Cell one', 4], ['Cell two', 5]] as const) {
    await stageFirstName(page, 0, name);
    await page.getByRole('button', { name: 'Save all' }).click();
    await expect(page.getByText(/unsaved rows?$/)).toHaveCount(0);
    await expect.poll(() => stored()).toMatchObject({ first_name: name, version });
  }

  // Two rows at once, one of them at another version than the other.
  const secondId = await shownId(dataRows(page).nth(1), key);
  const bulk = page.getByRole('dialog', { name: 'Edit 2 rows' });
  // The grid grows when the bar of unsaved rows goes, reads a longer page and drops the selection.
  await expect(async () => {
    for (const row of [0, 1]) await dataRows(page).nth(row).getByRole('checkbox').first().check({ timeout: 2_000 });
    await page.getByTitle(/Apply one set of field changes/).click({ timeout: 2_000 });
    await expect(bulk).toBeVisible({ timeout: 2_000 });
  }).toPass({ timeout: 20_000 });
  await bulk.locator('#bulk-last_name').check();
  await bulk.getByRole('textbox', { name: /New value for Last Name/i }).fill('Bulk');
  await bulk.getByRole('button', { name: 'Apply to 2 rows' }).click();
  await expect(bulk).toBeHidden();
  await expect.poll(() => stored()).toMatchObject({ last_name: 'Bulk', version: 6 });
  await expect.poll(() => stored(secondId)).toMatchObject({ last_name: 'Bulk', version: 2 });

  // Another writer saves while the dialog is open: nothing is overwritten, what was typed stays.
  const dialog = await openEditRow(page, 0);
  await dialog.locator('#first_name').fill('Mine');
  await sqlRows(page, `UPDATE contacts SET last_name = 'Theirs', version = version + 1 WHERE ${key} = ${id}`);
  await dialog.getByRole('button', { name: 'Save', exact: true }).click();
  await expect(dialog.getByRole('alert')).toContainText(CONFLICT);
  await expect(dialog.locator('#first_name')).toHaveValue('Mine');
  expect(await stored()).toMatchObject({ first_name: 'Cell two', last_name: 'Theirs', version: 7 });
  await dialog.getByRole('button', { name: 'Load current row' }).click();
  await expect(dialog.locator('#last_name')).toHaveValue('Theirs');
  await expect(dialog.locator('#first_name')).toHaveValue('Cell two');
  await dialog.locator('#first_name').fill('Mine again');
  await dialog.getByRole('button', { name: 'Save', exact: true }).click();
  await expect(dialog).toBeHidden();
  await expect.poll(() => stored()).toMatchObject({ first_name: 'Mine again', last_name: 'Theirs', version: 8 });

  // The same race over staged cells: only the row that changed loses its edit.
  await gridSettled(page);
  await stageFirstName(page, 0, 'Lost');
  await stageFirstName(page, 1, 'Kept');
  await sqlRows(page, `UPDATE contacts SET last_name = 'Again', version = version + 1 WHERE ${key} = ${id}`);
  await page.getByRole('button', { name: 'Save all' }).click();
  const notice = page.getByRole('dialog').filter({ hasText: CONFLICT });
  await expect(notice).toBeVisible();
  await notice.getByRole('button', { name: 'Load current rows' }).click();
  await expect(notice).toBeHidden();
  await expect(page.getByText('1 unsaved row')).toBeVisible();
  await expect(cell(dataRows(page).first(), 'last_name')).toContainText('Again');
  await page.getByRole('button', { name: 'Save all' }).click();
  await expect.poll(() => stored(secondId)).toMatchObject({ first_name: 'Kept', version: 3 });
  expect(await stored()).toMatchObject({ first_name: 'Mine again', last_name: 'Again', version: 9 });
  await expect(dataGrid(page)).toBeVisible();
});

test('a row that has no version yet is saved twice, the second time with the version the first save set', async ({ page }) => {
  await openGuardedContacts(page, 'version INTEGER');
  const key = await keyColumn(page);
  const id = await shownId(dataRows(page).first(), key);
  const stored = async () =>
    (await sqlRows(page, `SELECT first_name, version FROM contacts WHERE ${key} = ${id}`))[0];
  expect(await stored()).toMatchObject({ version: null });

  const sent: unknown[] = [];
  page.on('request', (request) => {
    const detail = request.method() === 'POST' ? request.postData()?.match(/"detail":(\{[^}]*\})/)?.[1] : undefined;
    if (detail) sent.push(JSON.parse(detail).version);
  });
  await saveFirstName(page, 'First version');
  await expect.poll(() => stored()).toMatchObject({ first_name: 'First version', version: 1 });
  await saveFirstName(page, 'Second version');
  await expect.poll(() => stored()).toMatchObject({ first_name: 'Second version', version: 2 });
  expect(sent).toEqual([null, 1]);
});
