import { test, expect, Page } from '@playwright/test';
import { runQuickstart } from './helpers';

/**
 * R2-14: the secondary panes looked like a different product. The query
 * builder's footer buttons used an inline style of their own and rendered at
 * the browser's 16 px beside the app's 13 px; the ER diagram's Table select,
 * N-hop box and Export PNG were native controls (the number box with no
 * visible border); Charts and Pivot mixed native selects and 16 px text.
 *
 * Every pane control now comes from the shared set in app.css (.bifrost-btn,
 * .bifrost-control, the .bifrost-controls opt-in). Checked in both themes on
 * the computed style: each labelled button, select and text box in these
 * panes is the app's size, and each select and text box has the theme's own
 * border token (a native or token-less control fails either check).
 */

const PANES = ['Query builder', 'ER diagram', 'Charts', 'Pivot', 'Dashboards', 'Form builder', 'Reports'] as const;

async function openPane(page: Page, name: string): Promise<void> {
  const button = page.getByRole('button', { name, exact: true });
  await expect(button).toBeVisible({ timeout: 20_000 });
  await button.click();
}

/** Puts something in each pane so its working controls are on screen. */
async function prepare(page: Page, pane: (typeof PANES)[number]): Promise<void> {
  if (pane === 'Query builder') {
    const add = page.getByRole('button', { name: 'Add Customers' });
    await expect(add).toBeVisible({ timeout: 20_000 });
    if (await page.getByRole('button', { name: 'Remove Customers' }).count() === 0) await add.click();
    await expect(page.getByRole('button', { name: 'Remove Customers' })).toBeVisible();
  } else if (pane === 'Charts') {
    await page.getByLabel('Chart table').selectOption({ label: 'Orders' });
  } else if (pane === 'Pivot') {
    await page.getByLabel('Pivot table').selectOption({ label: 'Orders' });
  } else if (pane === 'Dashboards') {
    const add = page.getByRole('button', { name: 'Add count' });
    await expect(add).toBeEnabled({ timeout: 20_000 });
    await add.click();
  } else if (pane === 'Reports') {
    await page.getByRole('button', { name: 'New report' }).click();
    await page.getByRole('form', { name: 'Report editor' }).getByLabel('Report table').selectOption({ label: 'Orders' });
  } else if (pane === 'Form builder') {
    const table = page.locator('main.bifrost-pane select:visible').first();
    await expect(table).toBeVisible({ timeout: 20_000 });
    await table.selectOption({ index: 1 });
    await expect(page.getByRole('button', { name: 'Save', exact: true })).toBeVisible({ timeout: 20_000 });
  } else {
    await expect(page.getByLabel('N-hop neighbors')).toBeVisible({ timeout: 20_000 });
  }
}

interface Offender { pane: string; control: string; problem: string }

async function offenders(page: Page, pane: string): Promise<{ checked: number; bad: Offender[] }> {
  return page.evaluate((paneName) => {
    const visible = (el: Element) => { const r = el.getBoundingClientRect(); return r.width > 0 && r.height > 0; };
    const main = Array.from(document.querySelectorAll('main.bifrost-pane')).find(visible);
    if (!main) return { checked: 0, bad: [{ pane: paneName, control: 'pane', problem: 'no visible pane' }] };
    // The theme's border token, resolved to the rgb() a computed style reports.
    const probe = document.createElement('div');
    probe.style.borderColor = 'var(--void-border)';
    probe.style.borderStyle = 'solid';
    document.body.appendChild(probe);
    const token = getComputedStyle(probe).borderTopColor;
    probe.remove();
    const bad: { pane: string; control: string; problem: string }[] = [];
    let checked = 0;
    const controls = Array.from(main.querySelectorAll('button, select, input:not([type=checkbox]):not([type=radio]):not([type=hidden])'))
      .filter((el) => visible(el) && !el.closest('.react-flow, .cm-editor, .sql-console, [data-testid="builder-output"], [role="dialog"]'));
    for (const el of controls) {
      const style = getComputedStyle(el);
      const name = `${el.tagName.toLowerCase()} "${(el.getAttribute('aria-label') ?? el.textContent ?? '').trim().slice(0, 30)}"`;
      // Glyph buttons (+, ×, ↘) are icons, not labelled controls.
      if (el.tagName === 'BUTTON' && (el.textContent ?? '').trim().length < 2) continue;
      checked++;
      if (!['12px', '13px'].includes(style.fontSize)) bad.push({ pane: paneName, control: name, problem: `font-size ${style.fontSize}` });
      if (el.tagName !== 'BUTTON') {
        if (style.borderTopStyle === 'none' || style.borderTopWidth === '0px') bad.push({ pane: paneName, control: name, problem: 'no border' });
        else if (style.borderTopColor !== token) bad.push({ pane: paneName, control: name, problem: `border ${style.borderTopColor}, token ${token}` });
      }
    }
    return { checked, bad };
  }, pane);
}

for (const theme of ['dark', 'light'] as const) {
  test(`every secondary pane uses the shared controls (${theme})`, async ({ page }) => {
    test.setTimeout(120_000);
    await page.emulateMedia({ colorScheme: theme });
    await page.setViewportSize({ width: 1440, height: 900 });
    await runQuickstart(page, 'E-commerce');
    await expect(page.locator('html')).toHaveClass(new RegExp(`\\b${theme}\\b`));
    const all: Offender[] = [];
    for (const pane of PANES) {
      await openPane(page, pane);
      await prepare(page, pane);
      const { checked, bad } = await offenders(page, pane);
      // Control: each pane has controls to check.
      expect(checked, `${pane}: controls checked`).toBeGreaterThan(1);
      all.push(...bad);
    }
    expect(all).toEqual([]);
  });
}
