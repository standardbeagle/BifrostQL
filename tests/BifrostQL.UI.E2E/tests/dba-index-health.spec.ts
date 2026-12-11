import { test, expect, type Page } from '@playwright/test';
import AxeBuilder from '@axe-core/playwright';
import { reconnectReadOnly, runQuickstart, sqlRows } from './helpers';

/**
 * Index health on the SQLite quickstart (spec 2b): the sub-tab lists every index with its
 * measured page density, the density heatmap is keyboard-reachable with a text equivalent per
 * cell, a duplicate index is flagged, and Reindex goes through the DDL preview and runs only on
 * confirm. A read-only login sees the same preview with Apply refused and the reason given.
 */

const INDEX = 'ix_e2e_orders_status';
const DUPLICATE = 'ix_e2e_orders_status_copy';

async function openIndexHealth(page: Page) {
  await page.getByRole('button', { name: 'Performance', exact: true }).click();
  await page.getByRole('tab', { name: 'Index health', exact: true }).click();
  const panel = page.getByRole('tabpanel', { name: 'Index health' });
  await expect(panel.getByRole('region', { name: 'Indexes', exact: true })).toBeVisible({ timeout: 30_000 });
  return panel;
}

async function createIndexes(page: Page) {
  await sqlRows(page, `CREATE INDEX IF NOT EXISTS ${INDEX} ON orders (status)`);
  await sqlRows(page, `CREATE INDEX IF NOT EXISTS ${DUPLICATE} ON orders (status)`);
}

test('lists indexes with density, flags the duplicate, and reindexes through the preview', async ({ page }) => {
  await runQuickstart(page, 'E-commerce');
  await createIndexes(page);
  const panel = await openIndexHealth(page);

  const row = panel.locator(`tr[data-index="${INDEX}"]`);
  await expect(row).toBeVisible();
  await expect(row).toContainText('%');
  // Two identical indexes: both rows say so (H-15). The first by name is kept and badged
  // "duplicate (keep)"; its twin is the droppable "duplicate". Exactly that pair, no more.
  await expect(row.locator('.dba-indexes__badge')).toHaveText(['duplicate (keep)']);
  await expect(panel.locator(`tr[data-index="${DUPLICATE}"] .dba-indexes__badge`)).toHaveText(['duplicate']);
  await expect(panel.locator('.dba-indexes__badge').filter({ hasText: /^duplicate( \(keep\))?$/ })).toHaveCount(2);
  await expect(panel.getByRole('note').filter({ hasText: 'SQLite keeps no usage counters.' })).toBeVisible();
  await expect(panel.getByRole('alert')).toHaveCount(0);

  // The density heatmap: one Tab stop, arrow keys, and a text equivalent on each cell.
  const grid = panel.getByRole('grid', { name: /Page density by table/ });
  const first = grid.locator('[role="gridcell"][tabindex="0"]');
  await expect(first).toHaveCount(1);
  await first.focus();
  await expect(first).toHaveAttribute('aria-label', /, Index 1: .+ % full/);
  await page.keyboard.press('ArrowDown');
  await expect(grid.locator('[role="gridcell"]:focus')).toHaveAttribute('aria-label', /: (.+ % full|no data)$/);

  await panel.getByRole('button', { name: `Preview reindex of ${INDEX}`, exact: true }).click();
  const dialog = page.getByRole('dialog');
  await expect(dialog.getByLabel('Statements to run')).toHaveText(`REINDEX "main"."${INDEX}";`);
  await dialog.getByRole('button', { name: `Reindex ${INDEX}` }).click();
  await expect(panel.getByRole('status').filter({ hasText: `Reindex ${INDEX} finished in` })).toBeVisible({ timeout: 30_000 });
  await expect(dialog).toBeHidden();
});

test('a read-only login previews maintenance but cannot apply it', async ({ page }) => {
  await runQuickstart(page, 'E-commerce');
  await createIndexes(page);
  await reconnectReadOnly(page);
  const panel = await openIndexHealth(page);

  await panel.getByRole('button', { name: `Preview reindex of ${INDEX}`, exact: true }).click();
  const dialog = page.getByRole('dialog');
  await expect(dialog.getByLabel('Statements to run')).toHaveText(`REINDEX "main"."${INDEX}";`);
  const apply = dialog.getByRole('button', { name: `Reindex ${INDEX}` });
  await expect(apply).toHaveAttribute('aria-disabled', 'true');
  await expect(dialog).toContainText('This database is open read-only.');
});

test('the Index health tab has no serious axe violations', async ({ page }) => {
  await runQuickstart(page, 'E-commerce');
  await createIndexes(page);
  await openIndexHealth(page);
  const result = await new AxeBuilder({ page })
    .include('.dba-indexes')
    .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa'])
    .analyze();
  const serious = result.violations
    .filter((v) => v.impact === 'serious' || v.impact === 'critical')
    .map((v) => `${v.id}: ${v.nodes.map((n) => n.target.join(' ')).join(', ')}`);
  expect(serious).toEqual([]);
});
