import { test, expect } from '@playwright/test';
import AxeBuilder from '@axe-core/playwright';
import { runQuickstart } from './helpers';

/**
 * Axe over query analysis (DBA slice C) in both themes: the Queries view of the Performance
 * pane, and the plan dialog opened from the SQL console with each of its views.
 */

const TAGS = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa'];

function serious(result: Awaited<ReturnType<AxeBuilder['analyze']>>): string[] {
  return result.violations
    .filter((v) => v.impact === 'serious' || v.impact === 'critical')
    .map((v) => `${v.id}: ${v.nodes.map((n) => n.target.join(' ')).join(', ')}`);
}

for (const theme of ['dark', 'light'] as const) {
  test(`the plan dialog has no serious axe violations (${theme})`, async ({ page }) => {
    // The theme follows the OS until the user picks one.
    await page.emulateMedia({ colorScheme: theme });
    await runQuickstart(page, 'E-commerce');
    await page.getByRole('button', { name: 'SQL', exact: true }).click();
    await page.locator('.sql-console .cm-content').click();
    await page.keyboard.type('SELECT p.name FROM products p WHERE p.product_id = 1 ORDER BY p.name');
    await page.getByRole('button', { name: 'Explain', exact: true }).click();
    const dialog = page.getByRole('dialog', { name: 'Estimated plan' });
    await expect(dialog.locator('.dba-plan-graph[data-laid-out="true"]')).toBeVisible({ timeout: 20_000 });

    for (const tab of ['Graph', 'Operators', 'Icicle', 'Raw']) {
      await dialog.getByRole('tab', { name: tab }).click();
      const result = await new AxeBuilder({ page }).include('.dba-plan-dialog').withTags(TAGS).analyze();
      expect.soft(serious(result), `${tab} view`).toEqual([]);
    }
  });

  test(`the Queries view has no serious axe violations (${theme})`, async ({ page }) => {
    // The theme follows the OS until the user picks one.
    await page.emulateMedia({ colorScheme: theme });
    await runQuickstart(page, 'E-commerce');
    await page.getByRole('button', { name: 'Performance', exact: true }).click();
    await page.getByRole('tab', { name: 'Queries', exact: true }).click();
    const panel = page.getByRole('tabpanel', { name: 'Queries' });
    await expect(panel.getByRole('note').or(panel.getByRole('table')).first()).toBeVisible({ timeout: 20_000 });
    const result = await new AxeBuilder({ page }).include('.dba-queries').withTags(TAGS).analyze();
    expect(serious(result)).toEqual([]);
  });
}
