import { test, expect, type Page } from '@playwright/test';
import { cell, dataRows, openEditRow, openTable, runQuickstart, sqlRows } from './helpers';

/**
 * T-07: a foreign key whose value names no row of the linked table (an
 * orphan) read as NULL in the grid, hiding the data issue. It now shows the
 * key, marked as matching nothing, and a NULL key still reads NULL.
 *
 * IoT Sensors has both kinds of link: alerts.sensor_id is a declared
 * constraint (REFERENCES sensors), sensor_readings.sensor_id has none and is
 * linked to sensors by its name. Each gets an orphan row with key 0 first in
 * key order, so it is on the first page.
 */
async function insertOrphans(page: Page): Promise<void> {
  // The constraint is enforced per connection; the legacy data this models
  // predates it (or was loaded with it off).
  await sqlRows(page, "PRAGMA foreign_keys = OFF; INSERT INTO alerts (alert_id, sensor_id, severity, message) VALUES (0, 9999, 'warning', 'orphan alert'); SELECT 1 AS ok");
  await sqlRows(page, 'INSERT INTO sensor_readings (reading_id, sensor_id, value, recorded_at_epoch) VALUES (0, 9999, 1.5, 1700000000); SELECT 1 AS ok');
  expect(await sqlRows(page, 'SELECT alert_id FROM alerts WHERE sensor_id = 9999')).toHaveLength(1);
}

test.describe('Foreign keys with no linked row (IoT Sensors)', () => {
  test.beforeEach(async ({ page }) => {
    await runQuickstart(page, 'IoT Sensors');
    await insertOrphans(page);
  });

  for (const [kind, table] of [['a declared constraint', 'alerts'], ['a link inferred from the column name', 'sensor_readings']] as const) {
    test(`${kind}: the grid shows the orphan key, marked, never NULL`, async ({ page }) => {
      await openTable(page, table);
      const orphan = cell(dataRows(page).first(), 'sensor_id');
      const marked = orphan.locator('[data-unmatched-key]');
      await expect(marked).toBeVisible();
      await expect(marked).toContainText('9999');
      await expect(orphan).toContainText(/no matching .+ row/);
      await expect(orphan).not.toContainText('NULL');
      // Control: a row whose sensor exists still links to it, unmarked.
      const linked = cell(dataRows(page).nth(1), 'sensor_id');
      await expect(linked.getByRole('link')).toBeVisible();
      await expect(linked.locator('[data-unmatched-key]')).toHaveCount(0);
    });
  }

  test('the record dialog names the orphan key as matching nothing', async ({ page }) => {
    await openTable(page, 'alerts');
    const dialog = await openEditRow(page, 0);
    await expect(dialog).toContainText(/9999 \(no matching .+ row\)/);
  });
});
