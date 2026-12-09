import { test, expect, type Page } from '@playwright/test';
import AxeBuilder from '@axe-core/playwright';
import { runQuickstart, sqlRows } from './helpers';

/**
 * Live recording on the SQLite quickstart (spec 2e, slice D). SQLite has no server capture,
 * so a recording holds bifrostui's own statements: the SQL console's (source `console`) and
 * the editor's GraphQL reads (source `api`). The view polls only while the Performance pane
 * shows it; stopping ends the recording on the host.
 */

async function openRecording(page: Page) {
  await page.getByRole('button', { name: 'Performance', exact: true }).click();
  await page.getByRole('tab', { name: 'Recording', exact: true }).click();
  const panel = page.getByRole('tabpanel', { name: 'Recording' });
  await expect(panel.getByRole('button', { name: 'Start recording' })).toBeVisible({ timeout: 20_000 });
  return panel;
}

test('a recording captures the console and the API, pauses while hidden, and stops', async ({ page }) => {
  const polls: number[] = [];
  page.on('request', (request) => {
    if (new URL(request.url()).pathname === '/_bridge/dba-recording-poll') polls.push(Date.now());
  });

  await runQuickstart(page, 'E-commerce');
  let panel = await openRecording(page);
  // SQLite has no server side to capture: a note, never an alert.
  await expect(panel.getByRole('note', { name: 'Server capture' })).toBeVisible();
  await panel.getByRole('button', { name: 'Start recording' }).click();
  await expect(panel.getByRole('button', { name: 'Stop recording' })).toBeVisible();

  // A console statement through the same bridge kind the SQL pane uses.
  const marker = `dba_rec_${Date.now()}`;
  await sqlRows(page, `SELECT '${marker}' AS marker, COUNT(*) AS n FROM products`);
  const table = panel.getByRole('region', { name: 'Statement table' });
  const consoleRow = table.getByRole('row').filter({ hasText: marker });
  await expect(consoleRow).toBeVisible({ timeout: 10_000 });
  await expect(consoleRow).toContainText('console');

  // The editor's own GraphQL read of a table: an api statement with its GraphQL path.
  await page.getByRole('button', { name: 'Data', exact: true }).click();
  await page.locator('a.plain-link[href="/products"]').first().click();
  await expect(page.getByRole('heading', { name: 'Products', level: 2 })).toBeVisible({ timeout: 10_000 });

  // Hidden pane: no poll requests.
  const hiddenAt = Date.now();
  await page.waitForTimeout(3_500);
  expect(polls.filter((t) => t > hiddenAt + 500), 'no dba-recording-poll while the pane is hidden').toEqual([]);

  panel = page.getByRole('tabpanel', { name: 'Recording' });
  await page.getByRole('button', { name: 'Performance', exact: true }).click();
  await expect(panel.getByRole('button', { name: 'Stop recording' })).toBeVisible();
  const apiRow = panel.getByRole('region', { name: 'Statement table' }).getByRole('row').filter({ hasText: 'products' }).filter({ hasText: 'api' });
  await expect(apiRow.first()).toBeVisible({ timeout: 10_000 });

  await panel.getByRole('button', { name: 'Stop recording' }).click();
  await expect(panel.getByText(/Stopped: you stopped it/)).toBeVisible();
  await expect(panel.getByRole('alert')).toHaveCount(0);

  const list = await page.request.post('/_bridge/dba-recording-list', {
    headers: { 'X-Bifrost-Bridge': '1', 'Content-Type': 'application/json' },
    data: {},
  });
  const { result } = await list.json() as { result: { recordings: { state: string }[] } };
  expect(result.recordings.filter((r) => r.state === 'running')).toEqual([]);

  // Families and the latency table render from the same rows.
  await panel.getByRole('radio', { name: 'Statement families' }).check();
  await expect(panel.getByRole('region', { name: 'Statement families' })).toContainText(marker);
  await panel.getByRole('radio', { name: 'Latency over time' }).check();
  await expect(panel.getByRole('region', { name: 'Latency over time' })).toBeVisible();
});

test('the Recording view has no serious axe violations while showing statements', async ({ page }) => {
  await runQuickstart(page, 'E-commerce');
  const panel = await openRecording(page);
  await panel.getByRole('button', { name: 'Start recording' }).click();
  await sqlRows(page, 'SELECT COUNT(*) AS n FROM products');
  await expect(panel.getByRole('region', { name: 'Statement table' }).getByRole('row')).not.toHaveCount(1, { timeout: 10_000 });
  for (const theme of ['dark', 'light'] as const) {
    await page.evaluate((t) => document.documentElement.classList.toggle('light', t === 'light'), theme);
    const result = await new AxeBuilder({ page })
      .include('.dba-recording')
      .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa'])
      .analyze();
    const serious = result.violations
      .filter((v) => v.impact === 'serious' || v.impact === 'critical')
      .map((v) => `${theme} ${v.id}: ${v.nodes.map((n) => n.target.join(' ')).join(', ')}`);
    expect(serious).toEqual([]);
  }
  await panel.getByRole('button', { name: 'Stop recording' }).click();
});
