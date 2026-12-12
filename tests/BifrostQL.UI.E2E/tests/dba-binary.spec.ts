import { test, expect, type Page } from '@playwright/test';
import { runQuickstart, openTable, dataRows, cell, sqlRows, reconnectSqlite } from './helpers';
import { expectAxeCleanInBothThemes } from './dba-datatools-helpers';

/**
 * Slice G3: binary inspection from the SQL console. A BLOB cell gets an Inspect action that
 * opens the shared edit-db viewer: a truncated JPEG explains itself in one sentence and offers
 * Hex view and Download; the hex view shows the bytes; a PDF renders with pdf.js (worker
 * bundled, so no request leaves the local host).
 */
const TRUNCATED_JPEG = 'FFD8FFE000104A46494600010100000100010000FFDB004300080606070605080707070909080A0C140D0C0B0B0C1912130F';
const PDF =
  '255044462D312E340A312030206F626A3C3C2F547970652F436174616C6F672F50616765732032203020523E3E656E646F626A0A' +
  '322030206F626A3C3C2F547970652F50616765732F4B6964735B33203020525D2F436F756E7420313E3E656E646F626A0A' +
  '332030206F626A3C3C2F547970652F506167652F506172656E742032203020522F4D65646961426F785B302030203230302032303' +
  '05D3E3E656E646F626A0A747261696C65723C3C2F526F6F742031203020523E3E0A2525454F460A';

async function runSql(page: Page, sql: string): Promise<void> {
  await page.getByRole('button', { name: 'SQL', exact: true }).click();
  const editor = page.locator('.cm-content').first();
  await expect(editor).toBeVisible({ timeout: 10_000 });
  await editor.click();
  await page.keyboard.press('Control+A');
  await page.keyboard.type(sql);
  await page.getByRole('button', { name: /^Run/ }).click();
  await expect(page.locator('.sql-console').getByText(/\b\d+ rows?\b/)).toBeVisible({ timeout: 20_000 });
}

test('a truncated JPEG explains itself, and Hex view shows its bytes', async ({ page }) => {
  const outside: string[] = [];
  page.on('request', (r) => { if (!/^https?:\/\/(localhost|127\.0\.0\.1)[:/]/.test(r.url()) && !r.url().startsWith('blob:') && !r.url().startsWith('data:')) outside.push(r.url()); });
  await runQuickstart(page, 'E-commerce');
  // big: a 1 MiB value, whose hex view must stay a window of rows however much is loaded.
  await runSql(page, `SELECT X'${TRUNCATED_JPEG}' AS photo, X'${PDF}' AS doc, zeroblob(1048576) AS big`);

  await page.getByRole('button', { name: 'Inspect photo of row 1' }).click();
  const dialog = page.getByRole('dialog', { name: /photo of row 1/ });
  await expect(dialog).toBeVisible();
  const note = dialog.getByTestId('broken-image');
  await expect(note).toHaveAttribute('data-diagnosis', 'truncated', { timeout: 10_000 });
  await expect(note).toContainText('This JPEG image is cut short');
  await expect(note).toContainText('without the FFD9 end-of-image marker');

  await note.getByRole('button', { name: 'Hex view' }).click();
  const dump = dialog.getByRole('region', { name: /Hex dump of photo of row 1/ });
  await expect(dump).toContainText('00000000');
  await expect(dump).toContainText('ff d8 ff e0');
  await dialog.getByLabel('Find in loaded bytes').fill('4a46');
  await expect(dialog.getByText(/Match 1 of 1 at offset 0x6/)).toBeVisible();

  await expectAxeCleanInBothThemes(page, '[role="dialog"]');
  await page.keyboard.press('Escape');
  await expect(dialog).toBeHidden();

  await page.getByRole('button', { name: 'Inspect doc of row 1' }).click();
  const pdf = page.getByRole('dialog', { name: /doc of row 1/ });
  await expect(pdf.getByText('Page 1 of 1')).toBeVisible({ timeout: 30_000 });
  await expect(pdf.getByRole('img', { name: /page 1 of 1/ })).toBeVisible();
  expect(outside, 'pdf.js and the viewer make no request beyond the local host').toEqual([]);
  await page.keyboard.press('Escape');
  await expect(pdf).toBeHidden();

  // A large value's hex view renders the rows in view, not all 4096 of the first 64 KiB, and
  // the keyboard reaches the end: the scroll region takes focus and End scrolls it.
  await page.getByRole('button', { name: 'Inspect big of row 1' }).click();
  const big = page.getByRole('dialog', { name: /big of row 1/ });
  await big.getByRole('group', { name: 'View as' }).getByRole('button', { name: 'Hex view' }).click();
  const bigDump = big.getByRole('region', { name: /Hex dump of big of row 1/ });
  await expect(bigDump.locator('table')).toHaveAttribute('aria-rowcount', '4097');
  await expect(bigDump.getByText('00000000', { exact: true })).toBeInViewport();
  const rendered = bigDump.locator('tbody tr:not([data-hex-spacer])');
  expect(await rendered.count()).toBeLessThan(100);
  // Every row is the height the window assumes: a row scrolled to by arithmetic is in view.
  await bigDump.evaluate((el) => { el.scrollTop = 2000 * 20; });
  await expect(bigDump.getByText('00007d00', { exact: true })).toBeInViewport();
  await bigDump.focus();
  await page.keyboard.press('End');
  await expect(bigDump.getByText('0000fff0', { exact: true })).toBeInViewport();
  expect(await rendered.count()).toBeLessThan(100);
  await expectAxeCleanInBothThemes(page, '[role="dialog"]');
});

test('the grid content panel opens a PDF column in the same viewer, with Hex view', async ({ page }) => {
  await runQuickstart(page, 'Blog');
  await sqlRows(page, 'CREATE TABLE attachments (attachment_id INTEGER PRIMARY KEY, body BLOB NOT NULL)');
  await sqlRows(page, `INSERT INTO attachments VALUES (1, X'${PDF}')`);
  await reconnectSqlite(page);
  await openTable(page, 'attachments');

  await cell(dataRows(page).first(), 'body').getByRole('button', { name: 'Expand content' }).click();
  const panel = page.getByRole('dialog');
  const viewer = panel.getByTestId('binary-viewer');
  await expect(viewer.getByText('Page 1 of 1')).toBeVisible({ timeout: 30_000 });
  // The panel header's Download; the viewer adds no second one.
  await expect(panel.getByRole('button', { name: 'Download' })).toHaveCount(1);
  await viewer.getByRole('group', { name: 'View as' }).getByRole('button', { name: 'Hex view' }).click();
  await expect(viewer.getByRole('region', { name: /Hex dump/ })).toContainText('25 50 44 46');
  await expectAxeCleanInBothThemes(page, '[role="dialog"]');
});
