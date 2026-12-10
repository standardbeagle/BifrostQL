import { test, expect, type Page } from '@playwright/test';
import AxeBuilder from '@axe-core/playwright';
import { reconnectReadOnly, runQuickstart, sqlRows } from './helpers';

/**
 * The index advisor (spec 2f, slice E) on the SQLite quickstart. SQLite has no statement
 * statistics, so its workload is a recording of bifrostui's own SQL: the spec records a
 * console query filtering on an unindexed column, asks the Advisor, previews and applies the
 * CREATE INDEX, and checks that SQLite then answers the query from the covering index. A
 * read-only reconnect still gets advice, but Apply is aria-disabled with the reason.
 */

const BRIDGE = { 'X-Bifrost-Bridge': '1', 'Content-Type': 'application/json' };

async function bridge(page: Page, kind: string, data: unknown): Promise<{ ok: boolean; result: any }> {
  const response = await page.request.post(`/_bridge/${kind}`, { headers: BRIDGE, data });
  const body = response.ok() ? await response.json() : null;
  return { ok: response.ok(), result: body?.result ?? null };
}

/**
 * Records `sql` run three times through the console's bridge kind and returns the recording's id.
 * `includeOwn` is what records bifrostui's own statements (console, API, builder); without it the
 * recording holds only what the server reports, and SQLite reports nothing.
 */
async function record(page: Page, sql: string): Promise<string> {
  const started = await bridge(page, 'dba-recording-start', { minDurationMs: 0, includeOwn: true });
  const id: string | undefined = started.result?.recordingId;
  expect(started.ok && id, 'dba-recording-start answers with a recording id').toBeTruthy();
  for (let i = 0; i < 3; i++) await sqlRows(page, sql);
  const polled = await bridge(page, 'dba-recording-poll', { recordingId: id });
  const texts: string[] = (polled.result?.events ?? []).map((e: { source: string; text: string }) => `${e.source}: ${e.text}`);
  expect(texts.filter((t) => t === `console: ${sql}`), `the recording holds the console statement (got ${JSON.stringify(texts)})`).toHaveLength(3);
  const stopped = await bridge(page, 'dba-recording-stop', { recordingId: id });
  expect(stopped.ok, 'dba-recording-stop answers').toBe(true);
  return id!;
}

/** The host's level-2 answer for a recording, as a failure message names it. */
async function adviceText(page: Page, recordingId: string): Promise<string> {
  const advice = await bridge(page, 'dba-index-suggestions', { level: 2, recordingId });
  const recorded = await bridge(page, 'dba-recording-poll', { recordingId });
  return `advisor: ${JSON.stringify(advice.result).slice(0, 1500)}\nrecording: ${JSON.stringify(recorded.result?.events?.map((e: { source: string; text: string }) => `${e.source}: ${e.text}`)).slice(0, 800)}`;
}

async function openAdvisor(page: Page) {
  await page.getByRole('button', { name: 'Performance', exact: true }).click();
  await page.getByRole('tab', { name: 'Advisor', exact: true }).click();
  const panel = page.getByRole('tabpanel', { name: 'Advisor' });
  await expect(panel.getByRole('form', { name: 'Advisor options' })).toBeVisible({ timeout: 20_000 });
  return panel;
}

async function analyzeRecording(page: Page, recordingId: string) {
  const panel = page.getByRole('tabpanel', { name: 'Advisor' });
  await panel.getByRole('radio', { name: 'From the workload' }).check();
  const source = panel.getByRole('combobox', { name: 'Statements from' });
  await source.focus();
  await expect(source.locator(`option[value="${recordingId}"]`)).toHaveCount(1, { timeout: 10_000 });
  await source.selectOption(recordingId);
  await panel.getByRole('button', { name: 'Analyze' }).click();
  return panel;
}

test('records a console query, previews and applies the covering index, and SQLite then uses it', async ({ page }) => {
  await runQuickstart(page, 'E-commerce', 'Full');
  const query = "SELECT order_id, total, ordered_at FROM orders WHERE status = 'shipped'";
  const recordingId = await record(page, query);

  await openAdvisor(page);
  const panel = await analyzeRecording(page, recordingId);
  const previewName = /^Preview CREATE INDEX ix_orders_status/;
  const preview = panel.getByRole('button', { name: previewName });
  await expect(preview, await adviceText(page, recordingId)).toBeVisible({ timeout: 20_000 });
  // A `has` locator resolves inside the row, so it must not be rooted at the panel.
  const row = panel.getByRole('row').filter({ has: page.getByRole('button', { name: previewName }) });
  await expect(row).toContainText('status');
  await expect(row).toContainText('total');

  await preview.click();
  const dialog = page.getByRole('dialog');
  const statements = dialog.getByLabel('Statements to run');
  await expect(statements).toContainText(/^CREATE INDEX "main"\."ix_orders_status[a-z_]*" ON "orders" \("status", /);
  const indexName = /"main"\."([a-z0-9_]+)"/.exec((await statements.textContent()) ?? '')![1];
  await dialog.getByRole('button', { name: 'Create index' }).click();
  await expect(dialog).toHaveCount(0);
  await expect(panel.getByRole('status').filter({ hasText: 'Create index done' })).toBeVisible();

  // The index exists, and the engine's own plan answers the recorded query from it alone.
  expect(await sqlRows(page, `SELECT name FROM sqlite_schema WHERE type = 'index' AND name = '${indexName}'`)).toHaveLength(1);
  const plan = await sqlRows(page, `EXPLAIN QUERY PLAN ${query}`);
  expect(plan.map((r) => String(r.detail)).join('\n')).toContain(`USING COVERING INDEX ${indexName}`);

  // Analysed again, that family is served.
  await panel.getByRole('button', { name: 'Analyze' }).click();
  await expect(panel.getByRole('button', { name: `Preview CREATE INDEX ${indexName}` })).toHaveCount(0, { timeout: 20_000 });
});

test('a read-only reconnect still gets advice, with Apply aria-disabled and the reason', async ({ page }) => {
  await runQuickstart(page, 'E-commerce', 'Full');
  await reconnectReadOnly(page);
  const recordingId = await record(page, 'SELECT total FROM orders WHERE shipping_cost = 0');

  await openAdvisor(page);
  const panel = await analyzeRecording(page, recordingId);
  const preview = panel.getByRole('button', { name: /^Preview CREATE INDEX ix_orders_shipping_cost/ });
  await expect(preview, await adviceText(page, recordingId)).toBeVisible({ timeout: 20_000 });
  await preview.click();
  const dialog = page.getByRole('dialog');
  await expect(dialog.getByLabel('Statements to run')).toContainText('CREATE INDEX');
  const apply = dialog.getByRole('button', { name: 'Create index' });
  await expect(apply).toHaveAttribute('aria-disabled', 'true');
  await expect(apply).toHaveAccessibleDescription(/read-only/i);
  await apply.focus();
  await expect(apply).toBeFocused();
});

for (const scheme of ['dark', 'light'] as const) {
  test(`the Advisor view has no serious axe violations (${scheme})`, async ({ page }) => {
    await page.emulateMedia({ colorScheme: scheme });
    await runQuickstart(page, 'E-commerce');
    const panel = await openAdvisor(page);
    // Whatever the engine answers (suggestions, notes or the no-input card), the controls are reachable by keyboard.
    await expect(panel.getByRole('note').or(panel.getByRole('table')).or(panel.getByRole('list')).first()).toBeVisible({ timeout: 20_000 });
    await panel.getByRole('radio', { name: 'Covering set' }).focus();
    await page.keyboard.press('ArrowLeft');
    await expect(panel.getByRole('radio', { name: 'From the workload' })).toBeChecked();
    const result = await new AxeBuilder({ page })
      .include('.dba-advisor')
      .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa'])
      .analyze();
    const serious = result.violations
      .filter((v) => v.impact === 'serious' || v.impact === 'critical')
      .map((v) => `${v.id}: ${v.nodes.map((n) => n.target.join(' ')).join(', ')}`);
    expect(serious).toEqual([]);
  });
}
