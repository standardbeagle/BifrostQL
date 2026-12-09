import { test, expect, type Page } from '@playwright/test';
import AxeBuilder from '@axe-core/playwright';
import { runQuickstart } from './helpers';

/**
 * The Performance pane's Monitor (slice F, spec 2g) and its flow diagrams (2d). On the SQLite
 * quickstart the server tiles explain why they do not apply (notes, never alerts), the files
 * tile lists the database file, and the row-flow sankey draws the schema's foreign keys.
 * The server engines' tiles are covered by BifrostQL.Dba.Test's MonitorSnapshotTests: the E2E
 * connect flow for SQL Server asks for its password through the credential prompt, which the
 * headless server cannot show.
 */

async function openMonitor(page: Page) {
  const paneButton = page.getByRole('button', { name: 'Performance', exact: true });
  await expect(paneButton).toBeVisible({ timeout: 20_000 });
  await paneButton.click();
  await page.getByRole('tab', { name: 'Monitor', exact: true }).click();
  const panel = page.getByRole('tabpanel', { name: 'Monitor' });
  await expect(panel).toBeVisible();
  return panel;
}

test('on SQLite the monitor explains the server tiles, lists the file and draws the flows', async ({ page }) => {
  await runQuickstart(page, 'E-commerce');
  const panel = await openMonitor(page);

  const files = panel.getByRole('region', { name: 'Database files' });
  await expect(files.getByRole('cell', { name: 'main', exact: true })).toBeVisible({ timeout: 20_000 });
  await expect(files.getByRole('columnheader', { name: 'Size', exact: true })).toBeVisible();

  for (const tile of ['Sessions', 'Blocking chain', 'Waits', 'Running now', 'Throughput']) {
    const region = panel.getByRole('region', { name: tile });
    await expect(region.getByRole('note')).toContainText('Not applicable');
  }
  await expect(panel.getByRole('alert')).toHaveCount(0);

  // Space flow (slice A's dba-space): main → tables, once that kind is implemented.
  const flows = panel.getByRole('region', { name: 'Flows' });
  await expect(flows.getByRole('note').or(flows.locator('figure, .dba-flow__empty')).first()).toBeVisible({ timeout: 20_000 });
  if (await flows.locator('figure').count() > 0) {
    await expect(flows.locator('figure').getByText('main', { exact: true })).toBeVisible();
    await expect(flows.locator('figure').getByText(/orders/).first()).toBeVisible();
  } else {
    test.info().annotations.push({ type: 'note', description: 'dba-space is not implemented on this tree yet; the space sankey was not drawn.' });
  }

  // Row flow: the E-commerce schema's foreign keys, parent → child.
  await flows.getByRole('radio', { name: 'Row flow (foreign keys)' }).check();
  const figure = flows.locator('figure');
  await expect(figure).toBeVisible({ timeout: 20_000 });
  await expect(figure.getByText('customers', { exact: true })).toBeVisible();
  await expect(figure.getByText('orders', { exact: true })).toBeVisible();

  // The data table is the text equivalent: the same flows as rows.
  await flows.getByRole('button', { name: 'Show as table' }).click();
  const table = flows.getByRole('table');
  await expect(table.getByRole('row', { name: /customers orders/ })).toBeVisible();
  await expect(panel.getByRole('alert')).toHaveCount(0);
});

test('the Monitor has no serious axe violations', async ({ page }) => {
  await runQuickstart(page, 'E-commerce');
  const panel = await openMonitor(page);
  await expect(panel.getByRole('region', { name: 'Database files' }).getByRole('table')).toBeVisible({ timeout: 20_000 });
  await panel.getByRole('radio', { name: 'Row flow (foreign keys)' }).check();
  await expect(panel.locator('figure')).toBeVisible({ timeout: 20_000 });
  const result = await new AxeBuilder({ page })
    .include('.dba-mon')
    .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa'])
    .analyze();
  const serious = result.violations
    .filter((v) => v.impact === 'serious' || v.impact === 'critical')
    .map((v) => `${v.id}: ${v.nodes.map((n) => n.target.join(' ')).join(', ')}`);
  expect(serious).toEqual([]);
});
