import { test, expect, type Page } from '@playwright/test';
import AxeBuilder from '@axe-core/playwright';
import { runQuickstart } from './helpers';

/**
 * The Explorer (slice A, spec 4): on the SQLite e-commerce quickstart the tree opens the
 * server and `main`, a table shows its rows and size, its indexes list under it, the tree is
 * a keyboard treegrid, and the space map draws one rectangle per table.
 */

const TABLES = ['categories', 'customers', 'addresses', 'products', 'orders', 'order_items', 'reviews', 'search_conversions'];

async function openExplorer(page: Page) {
  await runQuickstart(page, 'E-commerce');
  await page.getByRole('button', { name: 'Performance', exact: true }).click();
  const panel = page.getByRole('tabpanel', { name: 'Explorer' });
  const tree = panel.getByRole('treegrid', { name: 'Database objects' });
  await expect(tree).toBeVisible({ timeout: 20_000 });
  return { panel, tree };
}

// The DBA pane's one byte formatter (src/dba/bytes.ts, H-14): whole bytes, then binary units with
// three significant digits ("8.00 KiB", "12.5 KiB", "512 KiB").
const BYTES = /^(\d{1,4} B|\d\.\d{2} (KiB|MiB)|\d{2}\.\d (KiB|MiB)|\d{3,4} (KiB|MiB))$/;

const nodeRow = (scope: ReturnType<Page['locator']>, kind: string, name: string) =>
  scope.locator(`tr[data-node-kind="${kind}"][data-node-name="${name}"]`);

test('the object tree shows main, its tables with rows and size, and a table\'s indexes', async ({ page }) => {
  const { panel, tree } = await openExplorer(page);

  const main = nodeRow(tree, 'database', 'main');
  await expect(main).toHaveAttribute('aria-expanded', 'true', { timeout: 20_000 });
  for (const name of TABLES) await expect(nodeRow(tree, 'table', name)).toBeVisible();

  const customers = nodeRow(tree, 'table', 'customers');
  await expect(customers).toHaveAttribute('aria-level', '3');
  await expect(customers.locator('td[data-col="rows"]')).toHaveText(/\d/);
  await expect(customers.locator('td[data-col="reservedBytes"]')).toHaveText(BYTES);

  // Keyboard: focus the row, open it with ArrowRight, step into the first index, back out.
  await customers.click();
  await expect(customers).toBeFocused();
  await page.keyboard.press('ArrowRight');
  await expect(customers).toHaveAttribute('aria-expanded', 'true');
  const index = tree.locator('tr[data-node-kind="index"]').first();
  await expect(index).toBeVisible({ timeout: 20_000 });
  await expect(index).toHaveAttribute('aria-level', '4');
  await page.keyboard.press('ArrowDown');
  await expect(index).toBeFocused();
  await page.keyboard.press('ArrowLeft');
  await expect(customers).toBeFocused();
  await page.keyboard.press('ArrowLeft');
  await expect(customers).toHaveAttribute('aria-expanded', 'false');

  // Enter selects: the detail panel shows the table's definition and counts it exactly.
  await page.keyboard.press('Enter');
  const detail = panel.getByRole('region', { name: 'Details of customers' });
  await expect(detail).toBeVisible();
  await expect(detail.getByLabel('Definition')).toContainText('CREATE TABLE customers');
  await detail.getByRole('button', { name: 'Count rows' }).click();
  await expect(detail.getByRole('status')).toContainText('rows exactly', { timeout: 20_000 });
  await expect(panel.getByRole('alert')).toHaveCount(0);
});

test('the space map draws one rectangle per table and drills into one', async ({ page }) => {
  const { panel } = await openExplorer(page);
  await panel.getByRole('button', { name: 'Space map', exact: true }).click();
  const map = panel.getByRole('img', { name: /^Treemap of / });
  await expect(map).toBeVisible({ timeout: 20_000 });
  const tables = map.locator('g[data-cell-kind="table"]');
  await expect(tables).toHaveCount(TABLES.length);
  await map.locator('g[data-cell-name="customers"]').click();
  await expect(panel.getByRole('navigation', { name: 'Space map level' }).getByText('customers')).toBeVisible();
  await expect(map.locator('g[data-cell-kind="table"]')).toHaveCount(0);
  await expect(map.locator('g[data-cell-kind]').first()).toBeVisible();
});

test('the Explorer has no serious axe violations in the tree or the space map', async ({ page }) => {
  const { panel, tree } = await openExplorer(page);
  await expect(nodeRow(tree, 'table', 'customers')).toBeVisible({ timeout: 20_000 });
  await nodeRow(tree, 'table', 'customers').click();
  await page.keyboard.press('Enter');
  await expect(panel.getByRole('region', { name: 'Details of customers' })).toBeVisible();
  const scan = async () => {
    const result = await new AxeBuilder({ page })
      .include('.dba-pane')
      .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa'])
      .analyze();
    return result.violations
      .filter((v) => v.impact === 'serious' || v.impact === 'critical')
      .map((v) => `${v.id}: ${v.nodes.map((n) => n.target.join(' ')).join(', ')}`);
  };
  expect(await scan()).toEqual([]);
  await panel.getByRole('button', { name: 'Space map', exact: true }).click();
  await expect(panel.getByRole('img', { name: /^Treemap of / })).toBeVisible({ timeout: 20_000 });
  await panel.getByRole('button', { name: 'Show data table' }).click();
  expect(await scan()).toEqual([]);
});
