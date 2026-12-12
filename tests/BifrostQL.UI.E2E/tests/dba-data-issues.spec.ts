import { test, expect, type Page } from '@playwright/test';
import { cell, dataRows, gridSettled, runQuickstart, sqlRows } from './helpers';
import { expectAxeCleanInBothThemes, openDbaTab, pickTable, recordDbaAnswers } from './dba-datatools-helpers';

/**
 * Slice G4: Data issues. On IoT Sensors (the T-07 fixture: alerts.sensor_id is a declared key,
 * sensor_readings.sensor_id a link inferred from its name), the orphan finder reports the
 * orphan sensor 9999 on both links in the grid's own words, and "Open rows" lands on the grid
 * filtered to it, where the FK marker says the same thing.
 */
async function insertOrphans(page: Page): Promise<void> {
  await sqlRows(page, "PRAGMA foreign_keys = OFF; INSERT INTO alerts (alert_id, sensor_id, severity, message) VALUES (0, 9999, 'warning', 'orphan alert'); SELECT 1 AS ok");
  await sqlRows(page, 'INSERT INTO sensor_readings (reading_id, sensor_id, value, recorded_at_epoch) VALUES (0, 9999, 1.5, 1700000000); SELECT 1 AS ok');
}

test('orphans agree with the grid marker and open the orphan rows', async ({ page }) => {
  const answers = recordDbaAnswers(page);
  await runQuickstart(page, 'IoT Sensors');
  await insertOrphans(page);

  const panel = await openDbaTab(page, 'Data issues');
  await panel.getByRole('button', { name: 'Find orphans in every table' }).click();
  await expect(panel.getByRole('status').filter({ hasNotText: /^Loading/ })).toContainText(/^Orphans in [\d,]+ of [\d,]+ links?\.$/, { timeout: 60_000 });

  const inferred = panel.locator('[data-link-source="inferred"]').filter({ hasText: 'sensor_readings.sensor_id' });
  const declared = panel.locator('[data-link-source="constraint"]').filter({ hasText: 'alerts.sensor_id' });
  for (const card of [inferred, declared]) {
    await expect(card).toContainText(/9999 \(no matching .+ row\)/);
  }
  const wording = (await inferred.getByText(/9999 \(no matching .+ row\)/).textContent())!;

  await expectAxeCleanInBothThemes(page, '.dba-pane');

  await inferred.getByRole('button', { name: /Open rows: the 1 sensor_readings row holding 9999/ }).click();
  await gridSettled(page);
  await expect(dataRows(page)).toHaveCount(1, { timeout: 20_000 });
  // The grid's FK marker for the same value reads exactly as the finder did.
  await expect(cell(dataRows(page).first(), 'sensor_id')).toContainText(wording.replace(/^9999 /, ''));

  expect(answers.filter((a) => a.status !== 200)).toEqual([]);
});

test('duplicates and the column profile', async ({ page }) => {
  await runQuickstart(page, 'E-commerce');
  const panel = await openDbaTab(page, 'Data issues');
  await pickTable(panel, 'main.reviews');

  await panel.getByRole('button', { name: 'Duplicates', exact: true }).click();
  await panel.getByLabel('product_id', { exact: true }).check();
  await panel.getByRole('button', { name: 'Find duplicates' }).click();
  await expect(panel.getByRole('status').filter({ hasNotText: /^Loading/ })).toContainText(/duplicated values across \d+ rows|No duplicates\./, { timeout: 60_000 });

  await panel.getByRole('button', { name: 'Profile', exact: true }).click();
  await panel.getByRole('button', { name: 'Profile reviews' }).click();
  await expect(panel.getByRole('status').filter({ hasNotText: /^Loading/ })).toContainText(/\d+ rows/, { timeout: 60_000 });
  const rating = panel.locator('tr[data-column="rating"]');
  await expect(rating).toContainText('0 (0.0%)');
  await expect(rating.getByRole('img', { name: /Histogram of rating/ })).toBeVisible();
  // The null map's cells are focusable, each with its text.
  const nullMap = panel.getByRole('grid', { name: 'Empty values per column' });
  await expect(nullMap.getByRole('gridcell', { name: /rating: 0 NULL/ })).toBeVisible();
  await expect(nullMap.locator('[role="gridcell"][tabindex="0"]')).toHaveCount(1);

  await expectAxeCleanInBothThemes(page, '.dba-pane');
});
