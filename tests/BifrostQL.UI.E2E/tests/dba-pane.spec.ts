import { test, expect } from '@playwright/test';
import AxeBuilder from '@axe-core/playwright';
import { runQuickstart } from './helpers';

/**
 * The Performance pane's foundation (spec 4, Step 0): the pane opens on the SQLite
 * quickstart, every sub-tab renders, and each view's bridge kind answers 200 over the HTTP
 * bridge. Until a slice lands, a view shows the host's "not implemented yet" section as a
 * note card, never an alert. Each slice adds its own spec (dba-explorer.spec.ts, ...).
 */

const TABS = ['Explorer', 'Index health', 'Queries', 'Recording', 'Advisor', 'Monitor'] as const;

test('the Performance pane opens and every sub-tab renders its view', async ({ page }) => {
  const dbaAnswers: { kind: string; status: number }[] = [];
  page.on('response', (response) => {
    const match = /\/_bridge\/(dba-[a-z-]+)$/.exec(new URL(response.url()).pathname);
    if (match) dbaAnswers.push({ kind: match[1], status: response.status() });
  });

  await runQuickstart(page, 'E-commerce');
  const paneButton = page.getByRole('button', { name: 'Performance', exact: true });
  await expect(paneButton).toBeVisible({ timeout: 20_000 });
  await paneButton.click();
  await expect(paneButton).toHaveAttribute('aria-pressed', 'true');
  await expect(page.getByRole('heading', { name: 'Performance', level: 2 })).toBeVisible();

  for (const label of TABS) {
    const tab = page.getByRole('tab', { name: label, exact: true });
    await tab.click();
    await expect(tab).toHaveAttribute('aria-selected', 'true');
    const panel = page.getByRole('tabpanel', { name: label });
    await expect(panel).toBeVisible();
    await expect(panel.getByRole('heading', { name: label, level: 3 })).toBeVisible();
    // A landed slice shows its view (the Explorer's object tree); the rest still show the note.
    await expect(panel.locator('[role="note"], [role="treegrid"]').first()).toBeVisible({ timeout: 20_000 });
    await expect(panel.getByRole('alert')).toHaveCount(0);
  }

  // Keyboard: the tab list is one Tab stop with arrow keys inside it.
  await page.getByRole('tab', { name: 'Monitor' }).focus();
  await page.keyboard.press('Home');
  await expect(page.getByRole('tab', { name: 'Explorer' })).toBeFocused();
  await expect(page.getByRole('tab', { name: 'Explorer' })).toHaveAttribute('aria-selected', 'true');

  const kinds = new Set(dbaAnswers.map((a) => a.kind));
  for (const kind of ['dba-tree-children', 'dba-index-health', 'dba-top-queries', 'dba-capabilities', 'dba-index-suggestions', 'dba-monitor-snapshot']) {
    expect(kinds, `${kind} was asked`).toContain(kind);
  }
  expect(dbaAnswers.filter((a) => a.status !== 200), 'every dba-* answer is 200').toEqual([]);
});

test('the Performance pane has no serious axe violations', async ({ page }) => {
  await runQuickstart(page, 'E-commerce');
  await page.getByRole('button', { name: 'Performance', exact: true }).click();
  await expect(page.getByRole('tabpanel', { name: 'Explorer' }).locator('[role="note"], [role="treegrid"]').first()).toBeVisible({ timeout: 20_000 });
  const result = await new AxeBuilder({ page })
    .include('.dba-pane')
    .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa'])
    .analyze();
  const serious = result.violations
    .filter((v) => v.impact === 'serious' || v.impact === 'critical')
    .map((v) => `${v.id}: ${v.nodes.map((n) => n.target.join(' ')).join(', ')}`);
  expect(serious).toEqual([]);
});
