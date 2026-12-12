import { test, expect, type Page } from '@playwright/test';
import { runQuickstart } from './helpers';

/**
 * Query analysis (DBA slice C) on the SQLite quickstart: a statement run in the SQL console is
 * explained from the console's Explain button, the plan opens as a graph whose operators are
 * buttons reachable with Tab, and the selected operator's detail shows beside it. The axe pass
 * over the open plan dialog is in dba-queries-a11y.spec.ts.
 */

async function openSqlConsole(page: Page): Promise<void> {
  const button = page.getByRole('button', { name: 'SQL', exact: true });
  await expect(button).toBeVisible({ timeout: 20_000 });
  await button.click();
  await expect(page.locator('.sql-console .cm-content')).toBeVisible({ timeout: 10_000 });
}

test('Explain in the SQL console shows the plan as a keyboard-reachable graph', async ({ page }) => {
  await runQuickstart(page, 'E-commerce');
  await openSqlConsole(page);
  const editor = page.locator('.sql-console .cm-content');
  await editor.click();
  await page.keyboard.type('SELECT name, price FROM products WHERE product_id = 1');

  // The statement runs first, as a user would, then is explained.
  await page.getByRole('button', { name: /^Run/ }).click();
  await expect(page.locator('.sql-console').getByText(/\b1 row\b/)).toBeVisible({ timeout: 20_000 });

  const planAsked = page.waitForResponse((r) => r.url().endsWith('/_bridge/dba-plan'));
  await page.getByRole('button', { name: 'Explain', exact: true }).click();
  expect((await planAsked).status()).toBe(200);

  const dialog = page.getByRole('dialog', { name: 'Estimated plan' });
  await expect(dialog).toBeVisible();
  await expect(dialog.locator('.dba-plan-graph[data-laid-out="true"]')).toBeVisible({ timeout: 20_000 });
  const search = dialog.getByRole('button', { name: /^SEARCH .*products/ });
  await expect(search).toBeVisible();
  await expect(dialog.getByRole('button', { name: /^QUERY PLAN/ })).toBeVisible();
  await expect(dialog.getByText('This engine has no cost model', { exact: false })).toBeVisible();

  // Keyboard: Tab from the root operator reaches the SEARCH operator; Enter selects it.
  await dialog.getByRole('button', { name: /^QUERY PLAN/ }).focus();
  for (let i = 0; i < 4 && !(await search.evaluate((el) => el === document.activeElement)); i++) {
    await page.keyboard.press('Tab');
  }
  await expect(search).toBeFocused();
  await page.keyboard.press('Enter');
  await expect(search).toHaveAttribute('aria-pressed', 'true');
  const side = dialog.getByRole('complementary', { name: 'Selected operator' });
  await expect(side.getByRole('heading', { level: 4 })).toHaveText(/^SEARCH/);
  await expect(side).toContainText('products');

  // The operator list and raw text are tabs of the same plan.
  await dialog.getByRole('tab', { name: 'Raw' }).click();
  await expect(dialog.getByRole('tabpanel')).toContainText('SEARCH products');

  await page.keyboard.press('Escape');
  await expect(dialog).toBeHidden();
});

// At 375 px the dialog is 360 px wide and the operator detail kept 300 px beside
// the plan, leaving the graph about 40 px. The body is a .bifrost-split: below
// 640 px the detail goes under the plan, and the plan takes the dialog's width.
test('in a 375 px window the operator detail goes under the plan', async ({ page }) => {
  await runQuickstart(page, 'E-commerce');
  await openSqlConsole(page);
  await page.locator('.sql-console .cm-content').click();
  await page.keyboard.type('SELECT name, price FROM products WHERE product_id = 1');
  await page.getByRole('button', { name: 'Explain', exact: true }).click();
  const dialog = page.getByRole('dialog', { name: 'Estimated plan' });
  await expect(dialog.locator('.dba-plan-graph[data-laid-out="true"]')).toBeVisible({ timeout: 20_000 });
  await page.setViewportSize({ width: 375, height: 667 });
  const plan = dialog.getByRole('tabpanel');
  const side = dialog.getByRole('complementary', { name: 'Selected operator' });
  const p = (await plan.boundingBox())!;
  const s = (await side.boundingBox())!;
  expect(p.width, `plan ${JSON.stringify(p)}`).toBeGreaterThan(250);
  expect(s.y, `plan ${JSON.stringify(p)} side ${JSON.stringify(s)}`).toBeGreaterThanOrEqual(p.y + p.height - 1);
  expect(s.x + s.width).toBeLessThanOrEqual(375.5);
});

test('Explain (run) on SQLite says the engine has no actual plans', async ({ page }) => {
  await runQuickstart(page, 'E-commerce');
  await openSqlConsole(page);
  await page.locator('.sql-console .cm-content').click();
  await page.keyboard.type('SELECT name FROM products WHERE price > 10');
  await page.getByRole('button', { name: 'Explain (run)', exact: true }).click();
  const dialog = page.getByRole('dialog', { name: 'Actual plan' });
  await expect(dialog.getByRole('note')).toContainText('not available for this database', { timeout: 20_000 });
  await expect(dialog.getByRole('alert')).toHaveCount(0);
});

test('Explain asks for one statement when the buffer holds two', async ({ page }) => {
  await runQuickstart(page, 'E-commerce');
  await openSqlConsole(page);
  await page.locator('.sql-console .cm-content').click();
  await page.keyboard.type('SELECT 1; SELECT 2;');
  await page.getByRole('button', { name: 'Explain', exact: true }).click();
  await expect(page.locator('.sql-console__hint')).toHaveText('Explain one statement at a time: select the statement you want to explain.');
  await expect(page.getByRole('dialog')).toHaveCount(0);
});
