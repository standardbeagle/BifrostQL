import { test, expect } from '@playwright/test';
import { runQuickstart, openTable, dataRows, cell, sqlRows, reconnectSqlite } from './helpers';

/**
 * T-06: a binary column printed its base64 text in the grid ("/9j/4AAQSkZJRg…"),
 * with no Expand, so the image/file viewer was out of reach. A binary value now
 * shows its size and an Expand whatever its length; a large one (BLOB here,
 * VARBINARY(MAX) on SQL Server) is fetched only when expanded, and an image
 * opens as an image.
 */
// A 1x1 PNG.
const PNG_BASE64 = 'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==';
const PNG_BYTES = Buffer.from(PNG_BASE64, 'base64');
const CHECKSUM_HEX = '00112233445566778899AABBCCDDEEFF';

test.describe('Binary columns in the grid', () => {
  test.beforeEach(async ({ page }) => {
    await runQuickstart(page, 'Blog');
    await sqlRows(page, 'CREATE TABLE product_media (media_id INTEGER PRIMARY KEY, file_name TEXT NOT NULL, checksum VARBINARY(16) NULL, content BLOB NOT NULL)');
    await sqlRows(page, `INSERT INTO product_media VALUES (1, 'pixel.png', X'${CHECKSUM_HEX}', X'${PNG_BYTES.toString('hex')}')`);
    await reconnectSqlite(page);
    await openTable(page, 'product_media');
  });

  test('a short binary value shows its size and an Expand, not base64', async ({ page }) => {
    const checksum = cell(dataRows(page).first(), 'checksum');
    await expect(checksum).toContainText('16 bytes');
    await expect(checksum).not.toContainText(Buffer.from(CHECKSUM_HEX, 'hex').toString('base64').slice(0, 8));
    await expect(checksum.getByRole('button', { name: 'Expand content' })).toBeVisible();
  });

  test('a large binary value opens in the viewer as an image', async ({ page }) => {
    const content = cell(dataRows(page).first(), 'content');
    await expect(content).toContainText('content');
    await expect(content).not.toContainText(PNG_BASE64.slice(0, 8));
    await content.getByRole('button', { name: 'Expand content' }).click();

    const panel = page.getByRole('dialog');
    const image = panel.getByRole('img', { name: 'Content' });
    await expect(image).toBeVisible();
    await expect.poll(() => image.evaluate((img: HTMLImageElement) => img.naturalWidth)).toBe(1);
    await expect(panel.getByRole('button', { name: 'Download' })).toBeVisible();
    await expect(panel).toContainText(`${PNG_BYTES.length} bytes`);
  });
});
