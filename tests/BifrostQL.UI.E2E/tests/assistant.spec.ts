import { test, expect, Page } from '@playwright/test';
import AxeBuilder from '@axe-core/playwright';
import { runQuickstart, reconnectSqlite, sqlRows } from './helpers';

/**
 * LLM slice C5: the Assistant pane, on the E-commerce quickstart. The suite's server
 * (tests/BifrostQL.UI.E2E.Host) runs bifrostui with a scripted chat model, no network: a
 * question about a chart calls show_chart (the sum of orders.total per status), one about a
 * dashboard calls build_dashboard and then pin_to_dashboard. The tools are the real ones, run
 * under the profile the shell selected; the cards re-read their rows through /graphql.
 */

const RULES = [
  'main.conversations { chat-conversations: enabled; chat-title: title }',
  'main.messages { chat-messages: enabled; chat-role: role; chat-content: content; chat-conversation-fk: conversation_id; chat-created-at: created_at }',
  'main.orders { chat-connector: explore }',
].join('\n');

async function openPane(page: Page, name: string): Promise<void> {
  const button = page.getByRole('button', { name, exact: true });
  await expect(button).toBeVisible({ timeout: 20_000 });
  await button.click();
  await expect(button).toHaveAttribute('aria-pressed', 'true');
}

/** The chat tables in the quickstart database (from the Data pane, which reconnecting lands on). */
async function chatTables(page: Page): Promise<void> {
  await sqlRows(page, 'CREATE TABLE conversations (id INTEGER PRIMARY KEY, title TEXT NULL)');
  await sqlRows(page, `CREATE TABLE messages (id INTEGER PRIMARY KEY, conversation_id INTEGER NOT NULL REFERENCES conversations(id),
    role TEXT NOT NULL, content TEXT NULL, created_at DATETIME NULL)`);
  await reconnectSqlite(page);
}

/** A profile that declares the chat tables and exposes orders, applied and selected. */
async function chatProfile(page: Page, name: string): Promise<void> {
  await openPane(page, 'Metadata');
  const pane = page.locator('.bifrost-metadata-pane');
  await pane.getByRole('button', { name: 'New profile' }).click();
  await pane.getByLabel('Profile name').fill(name);
  await pane.getByLabel('Label', { exact: true }).fill('Sales assistant');
  await pane.getByRole('tab', { name: 'Rules' }).click();
  await pane.getByLabel('Rules, one per line').fill(RULES);
  await pane.getByRole('button', { name: 'Validate' }).click();
  await expect(pane.getByRole('status')).toHaveText('The profile is valid.', { timeout: 20_000 });
  await pane.getByRole('button', { name: 'Apply' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Apply' }).click();
  await expect(page.getByLabel('Profile', { exact: true })).toHaveValue(name, { timeout: 20_000 });
}

async function ask(page: Page, question: string): Promise<void> {
  const input = page.getByRole('textbox', { name: 'Ask the assistant' });
  await input.fill(question);
  await input.press('Enter');
}

test('the assistant charts orders by status, builds a cross-filtering dashboard, and pins it', async ({ page }) => {
  test.setTimeout(180_000);
  await runQuickstart(page, 'E-commerce');
  await chatTables(page);

  // The raw database has the tables but no metadata naming them: the pane says what it needs,
  // with no composer.
  await openPane(page, 'Assistant');
  await expect(page.getByRole('heading', { name: 'Database (raw) has no chat tables' })).toBeVisible({ timeout: 20_000 });
  // A-25: the pane names what is unresolved, not only the general checklist.
  await expect(page.getByRole('list', { name: 'Still unresolved:' }).getByRole('listitem')).toHaveText([
    "The raw database has no conversations table: no table is marked 'chat-conversations: enabled'.",
    /^The raw database has no messages table: no table is marked 'chat-messages: enabled'/,
  ]);
  await expect(page.getByRole('textbox', { name: 'Ask the assistant' })).toHaveCount(0);

  const profile = `c5-assistant-${Date.now()}`;
  await chatProfile(page, profile);

  const seeded = await sqlRows(page, 'SELECT status, SUM(total) AS total FROM orders GROUP BY status ORDER BY status');
  expect(seeded.length).toBeGreaterThan(1);

  // Every card request names the profile, by header (D2).
  const graphql: { body: string; profile: string | undefined }[] = [];
  page.on('request', (request) => {
    if (new URL(request.url()).pathname === '/graphql' && request.method() === 'POST')
      graphql.push({ body: request.postData() ?? '', profile: request.headers()['x-bifrostql-profile'] });
  });
  const aggregates: Record<string, unknown>[][] = [];
  page.on('response', async (response) => {
    const body = response.request().postData() ?? '';
    if (new URL(response.url()).pathname === '/graphql' && body.includes('ordersAggregate')) {
      const json = await response.json().catch(() => null) as { data?: { ordersAggregate?: Record<string, unknown>[] } } | null;
      if (json?.data?.ordersAggregate) aggregates.push(json.data.ordersAggregate);
    }
  });

  await openPane(page, 'Assistant');
  const log = page.getByRole('log', { name: 'Conversation' });
  await expect(page.getByRole('heading', { name: /^Ask about / })).toBeVisible({ timeout: 20_000 });

  // ---- show_chart: the bars are the seeded aggregate ----------------------------------------
  await ask(page, 'Chart the order totals by status');
  const chart = log.getByRole('article', { name: 'Order totals by status', exact: true });
  await expect(chart.locator('.recharts-bar-rectangle')).toHaveCount(seeded.length, { timeout: 30_000 });
  await expect(log.getByRole('list', { name: 'Tools the assistant used' }).first()).toContainText('show_chart');
  await expect(chart.locator('footer')).toHaveText(/^Live from .+, as Sales assistant$/);
  const groups = aggregates[0].map((row) => ({ status: row.status, total: (row._sum as { total: number }).total }));
  expect(groups.sort((a, b) => String(a.status).localeCompare(String(b.status))))
    .toEqual(seeded.map((row) => ({ status: row.status, total: expect.closeTo(Number(row.total), 6) })));
  await chart.getByRole('button', { name: 'Data', exact: true }).click();
  await expect(chart.getByRole('table').locator('tbody th')).toHaveText(seeded.map((row) => String(row.status)));
  expect(graphql.filter((request) => request.body.includes('ordersAggregate')).every((request) => request.profile === profile)).toBe(true);

  // A click on a bar opens its orders under the chart, filtered with _eq.
  const first = String(seeded[0].status);
  await chart.getByRole('button', { name: `Show rows for ${first}` }).click();
  const rows = chart.getByRole('region', { name: `Rows for ${first}`, exact: true });
  await expect(rows.getByRole('table')).toBeVisible({ timeout: 20_000 });
  expect(graphql.some((request) => request.body.includes(`"status":{"_eq":"${first}"}`) && request.profile === profile)).toBe(true);

  // ---- build_dashboard: tiles that cross-filter, then the pin proposal ----------------------
  await ask(page, 'Build me a dashboard of orders');
  const dashboard = log.getByRole('article', { name: 'Orders at a glance', exact: true });
  const tileChart = dashboard.getByRole('article', { name: 'Order totals by status tile', exact: true });
  const bars = tileChart.locator('.recharts-bar-rectangle');
  await expect(bars).toHaveCount(seeded.length, { timeout: 30_000 });
  await expect(log.getByRole('list', { name: 'Tools the assistant used' }).last()).toContainText('build_dashboard');
  const before = graphql.length;
  await bars.nth(0).click();
  await expect(dashboard.getByRole('region', { name: 'Dashboard filters' }).getByText(`Status: ${first}`)).toBeVisible();
  await expect.poll(() => graphql.slice(before).some((request) =>
    /\borders\b/.test(request.body) && request.body.includes(`{"status":{"_eq":"${first}"}}`) && request.profile === profile)).toBe(true);

  // a11y of the conversation with every card kind on screen.
  const scan = await new AxeBuilder({ page }).include('.assistant-pane')
    .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa', 'best-practice']).analyze();
  expect(scan.violations.filter((v) => v.impact === 'serious' || v.impact === 'critical').map((v) => `${v.id}: ${v.nodes[0]?.target.join(' ')}`)).toEqual([]);

  const pin = log.getByRole('article', { name: 'Pin “Orders at a glance” to “Order review”?' });
  // Keyboard: the pin button is reachable and pressed with Enter.
  const pinButton = pin.getByRole('button', { name: 'Pin to “Order review”' });
  await pinButton.focus();
  await page.keyboard.press('Enter');
  await expect(pin.getByRole('status')).toHaveText('Pinned. “Order review” is in the Dashboards pane.');
  await pin.getByRole('button', { name: 'Open in Dashboards' }).click();

  // ---- the pin is a normal dashboard of the Dashboards pane ----------------------------------
  await expect(page.getByRole('button', { name: 'Dashboards', exact: true })).toHaveAttribute('aria-pressed', 'true');
  // H-48: it opens on the dashboard the pin went to, not an empty "Untitled dashboard".
  await expect(page.getByRole('heading', { name: 'Order review', exact: true })).toBeVisible({ timeout: 20_000 });
  await expect(page.getByRole('article', { name: 'Order totals by status tile', exact: true }).locator('.recharts-bar-rectangle')).toHaveCount(seeded.length, { timeout: 30_000 });
  await expect(page.getByRole('article', { name: 'Orders tile', exact: true })).toBeVisible();
});
