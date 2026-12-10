import { expect, type Locator, type Page } from '@playwright/test';
import AxeBuilder from '@axe-core/playwright';

/** Opens the Performance pane and one of its sub-tabs; returns the tab's panel. */
export async function openDbaTab(page: Page, label: string): Promise<Locator> {
  const paneButton = page.getByRole('button', { name: 'Performance', exact: true });
  await expect(paneButton).toBeVisible({ timeout: 20_000 });
  await paneButton.click();
  const tab = page.getByRole('tab', { name: label, exact: true });
  await tab.click();
  await expect(tab).toHaveAttribute('aria-selected', 'true');
  const panel = page.getByRole('tabpanel', { name: label });
  await expect(panel).toBeVisible();
  return panel;
}

/**
 * Switches the colour theme the way a user's OS does: the header switch defaults to System, so
 * emulating the OS colour scheme picks the theme (as a11y.spec.ts does). Waits until the page is
 * in it and every finite transition has finished: axe samples colours, and a button caught
 * mid colour transition reports a contrast it never settles at.
 */
export async function setTheme(page: Page, theme: 'Light' | 'Dark'): Promise<void> {
  const scheme = theme === 'Light' ? 'light' : 'dark';
  await page.emulateMedia({ colorScheme: scheme });
  await expect(page.locator('html')).toHaveClass(new RegExp(`(^|\\s)${scheme}(\\s|$)`));
  await page.evaluate(async () => {
    // Two frames, so the class change's style recalc has started its transitions.
    await new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(r)));
    const finite = document.getAnimations().filter((a) => a.effect?.getComputedTiming().endTime !== Infinity);
    await Promise.all(finite.map((a) => a.finished.catch(() => undefined)));
  });
}

/** No serious or critical axe violation inside `selector`, in both themes. */
export async function expectAxeCleanInBothThemes(page: Page, selector: string): Promise<void> {
  for (const theme of ['Light', 'Dark'] as const) {
    await setTheme(page, theme);
    const result = await new AxeBuilder({ page })
      .include(selector)
      .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa'])
      .analyze();
    const serious = result.violations
      .filter((v) => v.impact === 'serious' || v.impact === 'critical')
      .map((v) => `${theme} ${v.id}: ${v.nodes.map((n) => n.target.join(' ')).join(', ')}`);
    expect(serious).toEqual([]);
  }
}

/** Records every /_bridge/dba-* answer, for "every answer was 200" checks. */
export function recordDbaAnswers(page: Page): { kind: string; status: number }[] {
  const answers: { kind: string; status: number }[] = [];
  page.on('response', (response) => {
    const match = /\/_bridge\/(dba-[a-z-]+)$/.exec(new URL(response.url()).pathname);
    if (match) answers.push({ kind: match[1], status: response.status() });
  });
  return answers;
}

/** Picks a table in a data-tools view's table select by its "schema.name" text. */
export async function pickTable(panel: Locator, qualified: string): Promise<void> {
  const select = panel.getByLabel('Table', { exact: true });
  await expect(select.locator('option', { hasText: qualified })).toHaveCount(1, { timeout: 20_000 });
  await select.selectOption({ label: qualified });
}
