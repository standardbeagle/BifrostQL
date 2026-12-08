import { test, expect, Page, Route } from '@playwright/test';
import { runQuickstart } from './helpers';

/**
 * The light/dark theme (G-06): the default follows the OS and updates live,
 * the header's switch (System / Light / Dark) persists across a reload, and the
 * theme is on the page before the app's script runs, so neither theme flashes
 * the other. Contrast in both themes is a11y.spec.ts's job.
 */

const html = (page: Page) => page.locator('html');
const themeClass = (theme: 'light' | 'dark') => new RegExp(`(^|\\s)${theme}(\\s|$)`);
const bodyBackground = (page: Page) => page.evaluate(() => getComputedStyle(document.body).backgroundColor);
const switchGroup = (page: Page) => page.getByRole('radiogroup', { name: 'Colour theme' });

/**
 * Loads the page with every script but the inline one held back, and returns
 * once the document is parsed: what is on screen then is what the first paint
 * shows. The held scripts are released by the returned function.
 */
async function loadWithoutApp(page: Page): Promise<() => Promise<void>> {
  const held: Route[] = [];
  let released = false;
  await page.route(/\.(js|tsx?)(\?.*)?$/, (route) => (released ? route.continue() : void held.push(route)));
  await page.goto('/', { waitUntil: 'commit' });
  await expect.poll(() => page.evaluate(() => document.readyState !== 'loading')).toBe(true);
  // The app has not run: #root is still the empty mount point.
  await expect(page.locator('#root')).toBeEmpty();
  return async () => {
    released = true;
    await Promise.all(held.map((route) => route.continue()));
  };
}

/** A token as the browser resolves it, e.g. `rgb(255, 255, 255)`. */
const resolvedColour = (page: Page, token: string) =>
  page.evaluate((name) => {
    const probe = document.createElement('div');
    probe.style.backgroundColor = `var(${name})`;
    document.body.appendChild(probe);
    const value = getComputedStyle(probe).backgroundColor;
    probe.remove();
    return value;
  }, token);

test.describe('Theme', () => {
  test.describe('before first paint', () => {
    test.use({ colorScheme: 'light' });

    test('an OS in light mode gets the light page before the app loads', async ({ page }) => {
      const release = await loadWithoutApp(page);
      await expect(html(page)).toHaveClass(themeClass('light'));
      await expect(html(page)).not.toHaveClass(themeClass('dark'));
      expect(await bodyBackground(page)).toBe('rgb(248, 250, 252)');
      await release();
    });

    test('a saved Dark choice beats a light OS before the app loads', async ({ page }) => {
      await page.goto('/');
      await page.evaluate(() => localStorage.setItem('bifrost-ui:theme', 'dark'));
      const release = await loadWithoutApp(page);
      await expect(html(page)).toHaveClass(themeClass('dark'));
      expect(await bodyBackground(page)).toBe('rgb(15, 23, 42)');
      await release();
      await expect(page.getByText('Try it now')).toBeVisible({ timeout: 15_000 });
      await expect(html(page)).toHaveClass(themeClass('dark'));
    });
  });

  test('System follows the OS, live, without a reload', async ({ page }) => {
    await page.emulateMedia({ colorScheme: 'light' });
    await page.goto('/');
    await expect(page.getByText('Try it now')).toBeVisible({ timeout: 15_000 });
    await expect(html(page)).toHaveClass(themeClass('light'));
    const lightSurface = await page.locator('.bifrost-welcome-container').evaluate((el) => getComputedStyle(el).backgroundColor);

    await page.emulateMedia({ colorScheme: 'dark' });
    await expect(html(page)).toHaveClass(themeClass('dark'));
    await expect.poll(() => page.locator('.bifrost-welcome-container').evaluate((el) => getComputedStyle(el).backgroundColor)).not.toBe(lightSurface);

    await page.emulateMedia({ colorScheme: 'light' });
    await expect(html(page)).toHaveClass(themeClass('light'));
  });

  test('the header switch is keyboard operable, applies at once and persists across a reload', async ({ page }) => {
    await page.emulateMedia({ colorScheme: 'dark' });
    await runQuickstart(page, 'Blog');
    const group = switchGroup(page);
    await expect(group).toBeVisible();
    const radio = (name: string) => group.getByRole('radio', { name, exact: true });
    await expect(radio('System')).toHaveAttribute('aria-checked', 'true');

    // One Tab stop: from the control after it (the transport toggle, which
    // follows the switch since R2-19), Shift+Tab lands on the checked option.
    const transport = page.locator('.bifrost-header__toggle');
    await transport.focus();
    await page.keyboard.press('Shift+Tab');
    await expect(radio('System')).toBeFocused();
    await page.keyboard.press('ArrowRight');
    await expect(radio('Light')).toBeFocused();
    await expect(radio('Light')).toHaveAttribute('aria-checked', 'true');
    await expect(html(page)).toHaveClass(themeClass('light'));
    // The next Tab leaves the group (the transport toggle), not the next option.
    await page.keyboard.press('Tab');
    await expect(transport).toBeFocused();

    // The editor's own surfaces follow: the grid's card background is light.
    expect(await resolvedColour(page, '--ui-card')).toBe('rgb(255, 255, 255)');

    await page.reload();
    await expect(html(page)).toHaveClass(themeClass('light'));
    await expect(switchGroup(page).getByRole('radio', { name: 'Light', exact: true })).toHaveAttribute('aria-checked', 'true', { timeout: 30_000 });
    expect(await page.evaluate(() => localStorage.getItem('bifrost-ui:theme'))).toBe('light');

    // Light is a fixed choice: an OS change does not move it.
    await page.emulateMedia({ colorScheme: 'light' });
    await page.emulateMedia({ colorScheme: 'dark' });
    await expect(html(page)).toHaveClass(themeClass('light'));

    // Back to System: the OS (dark) again.
    await switchGroup(page).getByRole('radio', { name: 'System', exact: true }).click();
    await expect(html(page)).toHaveClass(themeClass('dark'));
    expect(await page.evaluate(() => localStorage.getItem('bifrost-ui:theme'))).toBe('system');
  });

  test('the switch is on every screen before connecting, and a choice made there carries into the editor', async ({ page }) => {
    await page.emulateMedia({ colorScheme: 'dark' });
    await page.goto('/');
    await expect(page.getByText('Try it now')).toBeVisible({ timeout: 15_000 });
    const radio = (name: string) => switchGroup(page).getByRole('radio', { name, exact: true });

    // Welcome: keyboard alone. The switch is the page's first Tab stop.
    await page.locator('main').focus();
    await page.keyboard.press('Tab');
    await expect(radio('System')).toBeFocused();
    await page.keyboard.press('ArrowLeft');
    await expect(radio('Dark')).toHaveAttribute('aria-checked', 'true');
    await page.keyboard.press('ArrowLeft');
    await expect(radio('Light')).toHaveAttribute('aria-checked', 'true');
    await expect(html(page)).toHaveClass(themeClass('light'));

    // Quick Start, provider select and the connection form show the same choice.
    await page.getByText('Try it now').click();
    await expect(page.getByRole('button', { name: /launch|create|start/i }).first()).toBeVisible();
    await expect(radio('Light')).toHaveAttribute('aria-checked', 'true');
    await page.getByRole('button', { name: /Back/ }).first().click();
    await page.getByRole('button', { name: 'Connect', exact: true }).click();
    await expect(page.getByRole('heading', { name: 'Select Database Provider' })).toBeVisible();
    await expect(radio('Light')).toHaveAttribute('aria-checked', 'true');
    await page.getByRole('button', { name: /PostgreSQL/ }).first().click();
    await expect(page.getByRole('form')).toBeVisible();
    await radio('Dark').click();
    await expect(html(page)).toHaveClass(themeClass('dark'));

    // Saved: a reload keeps it, and the editor's header switch shows it.
    await page.reload();
    await expect(html(page)).toHaveClass(themeClass('dark'));
    await runQuickstart(page, 'Blog');
    await expect(page.locator('.bifrost-header').getByRole('radio', { name: 'Dark', exact: true })).toHaveAttribute('aria-checked', 'true');
    expect(await page.evaluate(() => localStorage.getItem('bifrost-ui:theme'))).toBe('dark');
  });

  test('a report prints black on white from the light theme too', async ({ page }) => {
    await page.emulateMedia({ colorScheme: 'light' });
    await runQuickstart(page, 'Blog');
    await expect(html(page)).toHaveClass(themeClass('light'));
    await page.getByRole('button', { name: 'Reports', exact: true }).click();
    await page.getByRole('button', { name: 'New report' }).click();
    const editor = page.getByRole('form', { name: 'Report editor' });
    await editor.getByLabel('Report name').fill(`Theme print ${Date.now()}`);
    await editor.getByLabel('Report table').selectOption({ label: 'Posts' });
    await editor.getByRole('checkbox', { name: 'Title', exact: true }).check();
    await editor.getByRole('button', { name: 'Save report' }).click();
    const report = page.locator('.bifrost-report');
    await expect(report.locator('tbody td').first()).toBeVisible({ timeout: 20_000 });

    await page.emulateMedia({ media: 'print', colorScheme: 'light' });
    const ink = await report.locator('tbody td').first().evaluate((el) => getComputedStyle(el).color);
    expect(ink).toBe('rgb(0, 0, 0)');
    const paper = await page.evaluate(() => getComputedStyle(document.body).backgroundColor);
    expect(paper).toBe('rgb(255, 255, 255)');
  });
});
