import { test, expect } from '@playwright/test';
import { runQuickstart, sqlRows } from './helpers';
import { expectAxeCleanInBothThemes, openDbaTab, pickTable, recordDbaAnswers } from './dba-datatools-helpers';

/**
 * Slice G2: View diff. The CRM quickstart's "showcase" profile soft-deletes deals and hides
 * contacts' timestamps. Raw vs API marks the deleted deal with its reason, stripes the hidden
 * columns, and the two SQL texts differ by the soft-delete predicate.
 */
test('the showcase profile hides a soft-deleted deal, and the diff says why', async ({ page }) => {
  const answers = recordDbaAnswers(page);
  await runQuickstart(page, 'CRM');
  await sqlRows(page, "UPDATE deals SET deleted_at = '2026-12-01 10:00:00' WHERE deal_id = (SELECT MIN(deal_id) FROM deals); SELECT 1 AS ok");
  const [{ deal_id: deletedId }] = await sqlRows(page, 'SELECT MIN(deal_id) AS deal_id FROM deals');

  const panel = await openDbaTab(page, 'View diff');
  await pickTable(panel, 'main.deals');
  await panel.getByLabel('API profile').selectOption({ label: 'Showcase (config-driven)' });

  const rows = panel.getByRole('region', { name: 'main.deals rows' });
  const deleted = rows.locator('tr[data-in-api="false"]').filter({ hasText: String(deletedId) }).first();
  await expect(deleted).toBeVisible({ timeout: 30_000 });
  await expect(deleted.locator('[data-reason="soft-deleted"]')).toHaveText('Soft-deleted');
  await expect(panel.getByText('soft-delete: deleted_at')).toBeVisible();

  // API mode leaves the deleted row out.
  await panel.getByRole('button', { name: 'API', exact: true }).click();
  await expect(rows.locator('tr[data-in-api="false"]')).toHaveCount(0);
  await panel.getByRole('button', { name: 'Diff', exact: true }).click();

  await panel.getByRole('button', { name: 'Show queries' }).click();
  await expect(panel.getByLabel('API SQL')).toContainText(/"deleted_at"\s+IS\s+NULL/i);
  await expect(panel.getByLabel('Raw SQL')).not.toContainText('WHERE');

  await expectAxeCleanInBothThemes(page, '.dba-pane');

  // Hidden columns are striped, with the reason in their header.
  await pickTable(panel, 'main.contacts');
  await panel.getByRole('button', { name: 'Raw', exact: true }).click();
  const createdAt = panel.getByRole('columnheader', { name: /created_at/ });
  await expect(createdAt).toHaveAttribute('data-hidden-in-api', 'true', { timeout: 30_000 });
  await expect(createdAt).toContainText('Hidden in API');

  expect(answers.filter((a) => a.kind === 'dba-view-diff' && a.status !== 200)).toEqual([]);
});

test('the Data pane table menu opens the table in View diff', async ({ page }) => {
  await runQuickstart(page, 'CRM');
  const menu = page.getByRole('button', { name: 'Actions for Deals' });
  await menu.hover();
  await menu.click();
  await page.getByRole('menuitem', { name: 'Raw vs API view' }).click();
  const panel = page.getByRole('tabpanel', { name: 'View diff' });
  await expect(panel).toBeVisible({ timeout: 20_000 });
  await expect(panel.getByLabel('Table', { exact: true }).locator('option:checked')).toHaveText('main.deals', { timeout: 20_000 });
  await expect(panel.getByRole('region', { name: 'main.deals rows' })).toBeVisible({ timeout: 30_000 });
});
