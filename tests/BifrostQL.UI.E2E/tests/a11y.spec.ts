import { test, expect, Page } from '@playwright/test';
import AxeBuilder from '@axe-core/playwright';
import { runQuickstart, openTable, dataRows, openEditRow, gridSettled, reconnectReadOnly } from './helpers';

/**
 * WCAG 2.2 AA guard: axe-core scans each key screen of the desktop UI and the
 * run fails on any serious or critical violation (unnamed controls, missing
 * required ARIA attributes, prohibited ARIA, contrast, aria-hidden over focusable
 * content). Moderate findings (landmark/region advice) are not gated here.
 *
 * Every screen is scanned whole, so a new control rendered through a shared
 * component (Button, Select, Dialog, the grid header) is held to the same bar
 * without a per-component test.
 */
const GATED = new Set(['serious', 'critical']);
/**
 * Moderate rules gated once fixed (R1-20), so they stay fixed: one banner
 * landmark (edit-db's bar used to be a second <header>), and an h1 on every
 * screen (provider select, connection form and quick start had only h2s).
 */
const GATED_RULES = new Set(['landmark-no-duplicate-banner', 'page-has-heading-one', 'region']);
/**
 * `region` (R2-21: the shell's skip link named `#main`, no element, so axe
 * took it for stray content outside every landmark on each editor screen) is
 * gated on every screen except those scanned with a menu or list open: Radix
 * portals a menu's content to <body>, outside the landmarks, while it is open.
 */
const OPEN_POPUP = ['region'] as const;

/**
 * Let entrance transitions finish first: axe samples colours, and a card caught
 * mid-fade reports its half-transparent text as a contrast failure. Infinite
 * animations (spinners, the fetch bar) never finish and are skipped.
 */
async function settleAnimations(page: Page): Promise<void> {
  await page.evaluate(async () => {
    const finite = document.getAnimations().filter((a) => a.effect?.getComputedTiming().endTime !== Infinity);
    await Promise.all(finite.map((a) => a.finished.catch(() => undefined)));
  });
}

async function expectNoSeriousViolations(page: Page, screen: string, ungated: readonly string[] = []): Promise<void> {
  await settleAnimations(page);
  const result = await new AxeBuilder({ page })
    .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa', 'best-practice'])
    .analyze();
  const gated = result.violations
    .filter((v) => GATED.has(v.impact ?? '') || GATED_RULES.has(v.id))
    .filter((v) => !ungated.includes(v.id));
  const lines = gated.flatMap((v) =>
    v.nodes.slice(0, 8).map((n) => `${screen}: ${v.id} [${v.impact}] ${n.target.join(' ')} :: ${n.failureSummary?.split('\n').slice(1, 2).join('').trim() ?? ''}`),
  );
  expect.soft(lines, `${screen}: serious/critical axe violations`).toEqual([]);
}

type PaneName = 'Data' | 'SQL' | 'Query builder' | 'Form builder' | 'Reports' | 'Charts' | 'Pivot' | 'Dashboards' | 'ER diagram' | 'Metadata' | 'Assistant';

async function openPane(page: Page, name: PaneName): Promise<void> {
  const button = page.getByRole('button', { name, exact: true });
  await expect(button).toBeVisible({ timeout: 20_000 });
  await button.click();
  await expect(button).toHaveAttribute('aria-pressed', 'true');
}

// One screen per test. A full-page axe scan is CPU-bound (the 50-row grid's
// colour-contrast pass is most of it), so each test's 60 s budget pays for one
// or two scans, never a batch: four scans in one test passed in 30 s alone and
// timed out at 66 s under a loaded runner (`pnpm -r test` runs this suite beside
// the vitest packages). Splitting also names the screen that failed.
//
// Every screen is scanned in both themes. The theme switch defaults to System,
// so emulating the OS colour scheme picks the theme the way a user's OS does;
// afterEach proves the page really was in that theme, so a theme that silently
// failed to apply cannot pass as a second dark run.
for (const theme of ['dark', 'light'] as const) {
  test.describe(`Accessibility (axe, serious and critical), ${theme} theme`, () => {
    test.use({ colorScheme: theme });
    test.afterEach(async ({ page }) => {
      await expect(page.locator('html')).toHaveClass(new RegExp(`(^|\\s)${theme}(\\s|$)`));
    });

    test.describe('before connecting', () => {
      // Each screen before the editor carries the theme switch, so every scan
      // here covers it too; this pins that it was on the page when scanned.
      test.afterEach(async ({ page }) => {
        await expect(page.getByRole('radiogroup', { name: 'Colour theme' })).toBeVisible();
      });

      test('welcome', async ({ page }) => {
        await page.goto('/');
        await expect(page.getByText('Try it now')).toBeVisible({ timeout: 15_000 });
        await expectNoSeriousViolations(page, 'welcome');
      });

      test('provider select and connection form', async ({ page }) => {
        await page.goto('/');
        await page.getByRole('button', { name: 'Connect', exact: true }).click();
        await expect(page.getByRole('heading', { name: 'Select Database Provider' })).toBeVisible();
        await expect(page.getByRole('radiogroup', { name: 'Colour theme' })).toBeVisible();
        await expectNoSeriousViolations(page, 'provider select');
        await page.getByRole('button', { name: /PostgreSQL/ }).first().click();
        await expect(page.getByRole('form')).toBeVisible();
        await expectNoSeriousViolations(page, 'connection form');
      });

      test('quick start', async ({ page }) => {
        await page.goto('/');
        await expect(page.getByText('Try it now')).toBeVisible({ timeout: 15_000 });
        await page.getByText('Try it now').click();
        await expect(page.getByRole('button', { name: /launch|create|start/i }).first()).toBeVisible();
        await expectNoSeriousViolations(page, 'quick start');
      });
    });

    test.describe('editor', () => {
      test.beforeEach(async ({ page }) => {
        await runQuickstart(page, 'Blog');
      });

      test('grid', async ({ page }) => {
        await openTable(page, 'posts');
        await expectNoSeriousViolations(page, 'grid');
      });

      // R1-16: Radix Select set aria-hidden on #root while its list was open and
      // left the page's controls focusable (aria-hidden-focus, serious).
      test('group by open', async ({ page }) => {
        await openTable(page, 'posts');
        await page.getByRole('combobox', { name: 'Group grid by column' }).click();
        await expect(page.getByRole('listbox')).toBeVisible();
        // The open list is modal: the page behind it, the h1 included, is inert
        // and axe leaves inert content out, so the h1 rule can't apply here.
        await expectNoSeriousViolations(page, 'group by open', ['page-has-heading-one', ...OPEN_POPUP]);
        await page.keyboard.press('Escape');
        await expect(page.getByRole('listbox')).toHaveCount(0);
        // Closing gives the page back: nothing is left inert and focus is on the trigger.
        await expect(page.locator('[inert]')).toHaveCount(0);
        await expect(page.getByRole('combobox', { name: 'Group grid by column' })).toBeFocused();
      });

      // G-20 / G-08 / G-10: numbered multi-sort headers, a refused Go to page
      // and the row Copy menu, scanned in the state a power user leaves them.
      test('multi-sort, page jump error and row copy menu', async ({ page }) => {
        await openTable(page, 'posts');
        const head = (label: string) => page.locator('thead th').filter({ has: page.getByRole('button', { name: `${label} column actions` }) });
        await head('Status').getByRole('button', { name: /^Status/ }).first().click();
        await head('Title').getByRole('button', { name: /^Title/ }).first().click({ modifiers: ['Shift'] });
        await expect(head('Title').getByTestId('sort-rank')).toHaveText('2');
        await gridSettled(page);
        const jump = page.getByRole('textbox', { name: 'Go to page' });
        await jump.fill('9999');
        await jump.press('Enter');
        await expect(page.getByRole('alert')).toContainText('Enter a page from 1 to');
        await dataRows(page).first().hover();
        await page.getByRole('button', { name: 'Copy row' }).click();
        await expect(page.getByRole('menuitem', { name: 'Copy as SQL INSERT' })).toBeVisible();
        await expectNoSeriousViolations(page, 'multi-sort, page jump error, row copy menu', OPEN_POPUP);
        await page.keyboard.press('Escape');
      });

      // N-04: the Go to record dialog, showing its not-found message.
      test('go to record dialog', async ({ page }) => {
        await openTable(page, 'post_tags');
        await page.getByRole('button', { name: 'Go to record' }).click();
        const dialog = page.getByRole('dialog', { name: 'Go to record' });
        await dialog.getByLabel('Post ID').fill('99999');
        await dialog.getByLabel('Tag ID').fill('1');
        await dialog.getByLabel('Tag ID').press('Enter');
        await expect(dialog.getByRole('alert')).toContainText('No Post Tags row has');
        await expectNoSeriousViolations(page, 'go to record dialog');
        await page.keyboard.press('Escape');
        await expect(dialog).toBeHidden();
      });

      test('column header menu', async ({ page }) => {
        await openTable(page, 'posts');
        await page.getByRole('button', { name: /column actions/i }).first().click();
        await expect(page.getByRole('menu')).toBeVisible();
        await expectNoSeriousViolations(page, 'column header menu', OPEN_POPUP);
        await page.keyboard.press('Escape');
        await expect(page.getByRole('menu')).toHaveCount(0);
      });

      // G-03: the chip row (a labelled list, remove buttons named from the chip
      // text) and the filter editor a chip opens.
      test('filter chips and the chip filter editor', async ({ page }) => {
        await openTable(page, 'posts');
        const tools = page.getByRole('region', { name: 'Table tools' });
        await tools.locator('input[type="search"]').fill('1');
        await tools.locator('input[type="search"]').press('Enter');
        await page.getByRole('button', { name: 'Title column actions' }).click();
        await page.getByRole('menuitem', { name: 'Filter' }).press('ArrowRight');
        await page.getByRole('menu').last().getByPlaceholder('Filter value...').fill('e');
        await expect(async () => {
          if (await page.getByRole('menu').count() > 0) await page.keyboard.press('Escape');
          await expect(page.getByRole('menu')).toHaveCount(0, { timeout: 500 });
        }).toPass({ timeout: 5_000 });
        await gridSettled(page);
        const chips = page.getByRole('list', { name: 'Active filters' });
        await expect(chips.getByRole('listitem')).toHaveCount(2);
        await expectNoSeriousViolations(page, 'filter chips');
        await page.getByRole('button', { name: /^Edit filter: Title contains e$/ }).click();
        await expect(page.getByRole('dialog', { name: 'Filter Title' })).toBeVisible();
        await expectNoSeriousViolations(page, 'chip filter editor');
        await page.keyboard.press('Escape');
        await expect(page.getByRole('dialog', { name: 'Filter Title' })).toHaveCount(0);
      });

      // G-05: the read-only notice and the aria-disabled Add of a connection that cannot write.
      test('read-only grid', async ({ page }) => {
        await reconnectReadOnly(page);
        await openTable(page, 'posts');
        await expect(page.getByTestId('table-access-notice')).toBeVisible();
        await expectNoSeriousViolations(page, 'read-only grid');
      });

      // Every grid toolbar item at once (read-only notice, quick search with
      // its Clear, a header filter chip, two sort keys) on a 640 px window, the
      // table list open over the grid: target-size found the quick search's
      // Clear half under Home and the chip's 20 px button.
      test('narrow window with filters, sort and the read-only notice', async ({ page }) => {
        await reconnectReadOnly(page);
        await openTable(page, 'posts');
        const head = (label: string) => page.locator('thead th').filter({ has: page.getByRole('button', { name: `${label} column actions` }) });
        await head('Status').getByRole('button', { name: /^Status/ }).first().click();
        await head('Title').getByRole('button', { name: /^Title/ }).first().click({ modifiers: ['Shift'] });
        await expect(head('Title').getByTestId('sort-rank')).toHaveText('2');
        const tools = page.getByRole('region', { name: 'Table tools' });
        await tools.locator('input[type="search"]').fill('1');
        await tools.locator('input[type="search"]').press('Enter');
        await page.getByRole('button', { name: 'Title column actions' }).click();
        await page.getByRole('menuitem', { name: 'Filter' }).press('ArrowRight');
        await page.getByRole('menu').last().getByPlaceholder('Filter value...').fill('e');
        await expect(async () => {
          if (await page.getByRole('menu').count() > 0) await page.keyboard.press('Escape');
          await expect(page.getByRole('menu')).toHaveCount(0, { timeout: 500 });
        }).toPass({ timeout: 5_000 });
        await gridSettled(page);
        await expect(page.getByRole('list', { name: 'Active filters' }).getByRole('listitem')).toHaveCount(2);
        await page.setViewportSize({ width: 640, height: 900 });
        await expect(page.getByRole('button', { name: 'Clear filter' })).toBeVisible();
        await expect(page.getByTestId('table-access-notice')).toBeVisible();
        // `region` gated: a column hover card no longer opens on the focus the
        // closing menu hands back, so none is left open outside the landmarks.
        await expectNoSeriousViolations(page, 'narrow grid toolbar');
      });

      test('edit dialog', async ({ page }) => {
        await openTable(page, 'posts');
        const dialog = await openEditRow(page, 0);
        await expectNoSeriousViolations(page, 'edit dialog');
        await page.keyboard.press('Escape');
        await expect(dialog).not.toBeVisible();
      });

      test('delete confirm', async ({ page }) => {
        await openTable(page, 'posts');
        await dataRows(page).first().hover();
        await page.locator('button[aria-label="Delete row"]').first().click();
        const confirm = page.getByRole('alertdialog').or(page.getByRole('dialog')).first();
        await expect(confirm).toBeVisible();
        await expectNoSeriousViolations(page, 'delete confirm');
        await page.keyboard.press('Escape');
      });

      test('detail panel', async ({ page }) => {
        await openTable(page, 'authors');
        await dataRows(page).first().click();
        await gridSettled(page);
        await expectNoSeriousViolations(page, 'detail panel');
      });

      test('sql console', async ({ page }) => {
        await openPane(page, 'SQL');
        const editor = page.locator('.cm-content').first();
        await editor.click();
        await page.keyboard.type('SELECT title FROM posts LIMIT 3');
        await page.getByRole('button', { name: /^Run/ }).click();
        await expect(page.locator('.sql-console').getByText(/\b\d+ rows?\b/)).toBeVisible({ timeout: 20_000 });
        await expectNoSeriousViolations(page, 'sql console');
      });

      // R1-20: React Flow's attribution link was #999 on a translucent grey.
      // axe reports that pairing as incomplete (it can't resolve the backdrop),
      // so the colours are pinned here.
      test('ER diagram attribution is readable', async ({ page }) => {
        await openPane(page, 'ER diagram');
        const link = page.locator('.react-flow__attribution a');
        await expect(link).toBeVisible({ timeout: 20_000 });
        const { color, background } = await link.evaluate((a) => ({
          color: getComputedStyle(a).color,
          background: getComputedStyle(a.parentElement!).backgroundColor,
        }));
        expect(color).not.toBe('rgb(153, 153, 153)');
        expect(background).toMatch(/^rgb\(/);
      });

      for (const pane of ['Query builder', 'Form builder', 'Reports', 'Charts', 'Pivot', 'Dashboards', 'ER diagram', 'Assistant'] as const) {
        test(`${pane} pane`, async ({ page }) => {
          await openPane(page, pane);
          await expectNoSeriousViolations(page, pane);
        });
      }

      // A profile with a hidden column and a refused rule: switches, the columns grid, the
      // problems list and "What the assistant sees" with a column marked removed.
      test('Metadata pane editing a profile', async ({ page }) => {
        await openPane(page, 'Metadata');
        await page.getByRole('button', { name: 'New profile' }).click();
        await page.getByLabel('Profile name').fill('a11y');
        await page.getByRole('switch', { name: 'Expose to assistant: posts' }).check();
        await page.getByRole('button', { name: 'Edit posts' }).click();
        await page.getByRole('switch', { name: 'Visible: posts.status' }).uncheck();
        await page.getByRole('button', { name: 'Validate' }).click();
        await expect(page.getByRole('list', { name: 'Columns of aggregate_posts' }).locator('del')).toHaveCount(1, { timeout: 20_000 });
        await expectNoSeriousViolations(page, 'Metadata pane');
      });

      // A drawn pie and the chart's data table, with its Show rows buttons.
      test('Charts pane with a pie and its data table', async ({ page }) => {
        await openPane(page, 'Charts');
        const chart = page.getByRole('region', { name: 'Chart panel' });
        await chart.getByLabel('Chart table').selectOption('posts');
        await chart.getByLabel('Chart dimension').selectOption('status');
        await chart.getByLabel('Chart type').selectOption('pie');
        await expect(chart.locator('path.recharts-sector').first()).toBeVisible({ timeout: 20_000 });
        await chart.getByRole('button', { name: 'Data table' }).click();
        await expect(chart.getByRole('table').getByRole('button', { name: /^Show rows for / }).first()).toBeVisible();
        await expectNoSeriousViolations(page, 'Charts pane, pie and data table');
      });

      // A KPI card over a date dimension: trend line, sparkline and target text.
      test('Charts pane with a KPI card', async ({ page }) => {
        await openPane(page, 'Charts');
        const chart = page.getByRole('region', { name: 'Chart panel' });
        await chart.getByLabel('Chart table').selectOption('posts');
        await chart.getByLabel('Chart dimension').selectOption('created_at');
        await chart.getByLabel('Chart type').selectOption('kpi');
        await chart.getByLabel('Chart target').fill('100');
        await expect(chart.getByRole('group', { name: /^Count: / })).toBeVisible({ timeout: 20_000 });
        await expectNoSeriousViolations(page, 'Charts pane, KPI card');
      });

      // Colour-scale cells carry their own text colour; totals and drill buttons.
      test('Pivot with a colour scale and totals', async ({ page }) => {
        await openPane(page, 'Pivot');
        await page.getByLabel('Pivot table').selectOption('posts');
        await page.getByLabel('Add pivot row').selectOption('category_id');
        await page.getByLabel('Pivot columns').selectOption('status');
        await page.getByLabel('Pivot value column').selectOption('post_id');
        await page.getByLabel('Pivot cell formatting').selectOption('scale');
        await expect(page.locator('.bifrost-pivot-grid tfoot td').last()).not.toHaveText('', { timeout: 20_000 });
        await expectNoSeriousViolations(page, 'Pivot, colour scale and totals');
      });

      test('shell confirm dialog: scanned, and focus comes back', async ({ page }) => {
        // The panes' confirm/prompt (src/lib/dialogs.tsx) render edit-db's
        // ConfirmDialog/PromptDialog, so they share its focus trap and return.
        await openPane(page, 'Reports');
        await page.getByRole('button', { name: 'New report' }).click();
        const editor = page.getByRole('form', { name: 'Report editor' });
        await editor.getByLabel('Report name').fill('A11y check');
        await editor.getByLabel('Report table').selectOption({ label: 'Posts' });
        await editor.getByRole('checkbox', { name: 'Title', exact: true }).check();
        await editor.getByRole('button', { name: 'Save report' }).click();

        const remove = page.getByRole('button', { name: 'Delete report' });
        await remove.focus();
        await page.keyboard.press('Enter');
        const confirm = page.getByRole('alertdialog').or(page.getByRole('dialog')).first();
        await expect(confirm).toBeVisible();
        await expect.poll(() => page.evaluate(() => !!document.activeElement?.closest('[role="dialog"],[role="alertdialog"]'))).toBe(true);
        await expectNoSeriousViolations(page, 'shell confirm dialog');

        // Cancelled: back on the button that opened it.
        await page.keyboard.press('Escape');
        await expect(confirm).not.toBeVisible();
        await expect(remove).toBeFocused();

        // Confirmed: the button is gone with the report; focus goes to the pane's
        // main region, never <body> or a hidden pane's region.
        await page.keyboard.press('Enter');
        await expect(confirm).toBeVisible();
        await confirm.getByRole('button', { name: 'Delete', exact: true }).click();
        await expect(confirm).not.toBeVisible();
        await expect(remove).toHaveCount(0);
        await expect.poll(() => page.evaluate(() => {
          const a = document.activeElement;
          return a ? `${a.tagName}${a.closest('[hidden]') ? ' hidden' : ''}` : 'none';
        })).toBe('MAIN');
      });
    });
  });
}
