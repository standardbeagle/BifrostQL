import { Page, Locator, expect } from '@playwright/test';

/**
 * Shared flow helpers for the edit-db editor UI.
 *
 * The editor was rewritten on a shadcn/Radix/Tailwind stack (commit 86fc0ef).
 * Key DOM facts these helpers encapsulate so specs don't hard-code them:
 *  - The sidebar table list and the data grid are BOTH shadcn <table>s. The
 *    data grid is distinguished by data-grid cells carrying `data-col-id`.
 *  - Sidebar table links are `a.plain-link[href="/<table>"]`.
 *  - The selected-table heading is an <h2> with the table's humanized label
 *    (edit-db useSchema sets `label: humanizeName(dbName)`, and the header
 *    renders `tableSchema?.label` — e.g. `deal_stages` shows as "Deal Stages"
 *    since commit 5927ef80). `humanizeTableName` below mirrors that transform.
 *  - Per-row Copy/Edit/Delete are revealed on row hover (or focus) in the
 *    row's own trailing actions cell (td[data-col-id="_actions"]), so they are
 *    located within the hovered row.
 *  - The create/edit form is a Radix dialog ([role=dialog][data-slot=dialog-content]).
 *    Short text fields are <input id="<column>">, long text and JSON a
 *    <textarea>; FK fields are Radix comboboxes.
 *    Submit is "Create" for insert, "Save" for edit.
 *  - Delete pops a confirm dialog with a "Delete row" button.
 */

export async function runQuickstart(page: Page, schemaDisplayName: string, dataSize = 'Sample'): Promise<void> {
  await page.goto('/');
  await expect(page.getByText('Try it now')).toBeVisible({ timeout: 15_000 });
  await page.getByText('Try it now').click();

  const card = page.getByText(schemaDisplayName, { exact: false }).first();
  await expect(card).toBeVisible();
  await card.click();

  // A size other than the default must really be picked: isVisible() does not
  // wait, so it read false before the size radios rendered and the run went
  // ahead on the sample seed.
  if (dataSize !== 'Sample') {
    const size = page.getByRole('radio', { name: new RegExp(dataSize, 'i') });
    await size.check();
    await expect(size).toBeChecked();
  }

  await page.getByRole('button', { name: /launch|create|start/i }).first().click();

  // Editor renders its sidebar table list once the schema is bound.
  await expect(page.locator('a.plain-link').first()).toBeVisible({ timeout: 30_000 });
}

/** The data grid table — disambiguated from the sidebar table by data-col-id cells. */
export function dataGrid(page: Page): Locator {
  return page.locator('table:has(td[data-col-id])');
}

/** Data rows of the grid (excludes the header row). */
export function dataRows(page: Page): Locator {
  // A page over 100 rows renders a window of them; its spacer rows are not rows.
  return dataGrid(page).locator('tbody tr:not([data-grid-spacer])');
}

/** A specific column cell within a data row. */
export function cell(row: Locator, colId: string): Locator {
  return row.locator(`td[data-col-id="${colId}"]`);
}

/**
 * The heading label the editor derives from a raw table name — the E2E mirror
 * of `@bifrostql/react`'s `humanizeTableName` for the plain names these
 * fixtures use: split on underscores/hyphens/camelCase, Title Case each word,
 * join with spaces. The real one also spells acronyms (ID, URL) and splits
 * digits ("Wide 001"); no table opened here has either.
 */
export function humanizeTableName(name: string): string {
  return name
    .replace(/([a-z])([A-Z])/g, '$1 $2')
    .split(/[_\-\s]+/)
    .filter(Boolean)
    .map(w => w.charAt(0).toUpperCase() + w.slice(1).toLowerCase())
    .join(' ');
}

export async function openTable(page: Page, table: string): Promise<void> {
  await page.locator(`a.plain-link[href="/${table}"]`).first().click();
  await expect(
    page.getByRole('heading', { name: humanizeTableName(table), level: 2 }),
  ).toBeVisible({ timeout: 10_000 });
  await expect(dataGrid(page)).toBeVisible({ timeout: 10_000 });
  await gridSettled(page);
}

/**
 * Wait until no data grid is fetching. A grid keeps its previous rows on screen while a
 * re-read (filter, sort, table switch) is in flight, and marks its scroll area
 * `aria-busy="true"` until the new rows land (data-table.tsx). A "first row is visible"
 * wait passes on those stale rows, so count or read rows only after this.
 */
export async function gridSettled(page: Page): Promise<void> {
  await expect(page.locator('[aria-busy="true"]:has(td[data-col-id])')).toHaveCount(0, { timeout: 10_000 });
}

/**
 * Hover a row and open its Edit dialog. Returns the dialog locator.
 *
 * The Edit button renders in the hovered row's actions cell, so it is
 * located within that row.
 */
export async function openEditRow(page: Page, rowIndex = 0): Promise<Locator> {
  const row = dataRows(page).nth(rowIndex);
  await row.hover();
  const editBtn = row.locator('button[aria-label="Edit row"]');
  await expect(editBtn).toBeVisible({ timeout: 5_000 });
  await editBtn.click();
  const dialog = page.locator('[role=dialog][data-slot=dialog-content]').first();
  await expect(dialog).toBeVisible({ timeout: 10_000 });
  return dialog;
}

/** Open the Add (create) dialog. Returns the dialog locator. */
export async function openAddRow(page: Page): Promise<Locator> {
  await page.getByRole('button', { name: /^add$/i }).first().click();
  const dialog = page.locator('[role=dialog][data-slot=dialog-content]').first();
  await expect(dialog).toBeVisible({ timeout: 10_000 });
  return dialog;
}

/** Delete the row at rowIndex via the hover action + confirm dialog. */
export async function deleteRow(page: Page, rowIndex = 0): Promise<void> {
  const row = dataRows(page).nth(rowIndex);
  await row.hover();
  const delBtn = row.locator('button[aria-label="Delete row"]');
  await expect(delBtn).toBeVisible({ timeout: 5_000 });
  await delBtn.click();
  const confirm = page.locator('[role=dialog]').filter({ hasText: /Delete \d+ row/ });
  await expect(confirm).toBeVisible({ timeout: 5_000 });
  await confirm.getByRole('button', { name: 'Delete row' }).click();
  await expect(confirm).not.toBeVisible({ timeout: 10_000 });
}

/**
 * Runs SQL against the bound database through the loopback HTTP bridge
 * (`--enable-http-bridge`, global-setup) and returns the rows keyed by column
 * name. Specs use it to check what a UI write actually stored, independent of
 * how the grid renders it.
 */
export async function sqlRows(page: Page, sql: string): Promise<Record<string, unknown>[]> {
  const response = await page.request.post('/_bridge/exec-sql', {
    headers: { 'X-Bifrost-Bridge': '1', 'Content-Type': 'application/json' },
    data: { sql },
  });
  expect(response.ok(), `exec-sql ${sql}: ${response.status()} ${await response.text()}`).toBe(true);
  const { result } = await response.json() as {
    result: { columns: { name: string }[]; rows: unknown[][] };
  };
  return result.rows.map((row) => Object.fromEntries(result.columns.map((c, i) => [c.name, row[i]])));
}

/**
 * Reopen the bound SQLite database read-only, the way a user would: Disconnect,
 * Connect, SQLite, a raw connection string with `Mode=ReadOnly`. The server's
 * model load then reads that the connection can write nothing, so every table
 * is offered read-only. Call after `runQuickstart`.
 */
export async function reconnectReadOnly(page: Page): Promise<void> {
  await reconnectSqlite(page, ';Mode=ReadOnly');
}

/**
 * Reopen the bound SQLite database through Disconnect and Connect, so the server
 * loads its model again: how a spec gets to see a table it created with
 * `sqlRows`. `options` is appended to the raw connection string.
 */
export async function reconnectSqlite(page: Page, options = ''): Promise<void> {
  const main = (await sqlRows(page, 'PRAGMA database_list')).find((db) => db.name === 'main');
  const file = String(main?.file ?? '');
  expect(file, 'the quickstart database is a file').not.toBe('');

  await page.getByRole('button', { name: 'Disconnect', exact: true }).click();
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: /SQLite/ }).first().click();
  const form = page.getByRole('form');
  await form.getByRole('checkbox', { name: 'Use connection string' }).check();
  await form.getByRole('textbox', { name: 'Connection String' }).fill(`Data Source=${file}${options}`);
  await form.getByRole('button', { name: 'Connect', exact: true }).click();
  await expect(page.locator('a.plain-link').first()).toBeVisible({ timeout: 30_000 });
}

/** Pick an option from a Radix select trigger by visible-text pattern. */
export async function selectOption(page: Page, trigger: Locator, optionPattern: RegExp): Promise<void> {
  await trigger.click();
  await page.getByRole('option', { name: optionPattern }).first().click();
}
