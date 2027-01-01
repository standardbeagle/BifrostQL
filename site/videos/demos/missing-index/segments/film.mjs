// missing-index: one slow query, the two indexes it lacks, and what they change.
//
// The desktop app is on screen throughout (#side, full frame); SQL Server's own
// count of the pages it read joins it on the left (#main, the stage's console)
// before and after. The query is Ada Park's order history on a shop of a
// million orders. Every number on screen is measured in the take, and the take
// throws when a claim of the narration does not hold.
import {openOn} from '../../../stage/desktop-take.mjs';
import {stageClient, sideFrame, split, onPage} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };

const QUERY = `SELECT o.id, o.status, p.name, i.quantity
FROM orders o
JOIN order_items i ON i.order_id = o.id
JOIN products p ON p.id = i.product_id
WHERE o.customer_id = 1
ORDER BY o.id DESC`;
const READS = {title: 'Page counter', endpoint: 'SET STATISTICS IO ON, same query', action: 'sql-reads', request: QUERY,
  hero: {column: 'pages read', label: 'pages read'}};
const INDEXES = ['ix_order_items_order_id_product_id_cov', 'ix_orders_customer_id_id_cov'];

export async function setup(d) {
  const side = await waitSide(d);
  const light = side.getByRole('radio', {name: 'Light'});
  await light.waitFor({state: 'attached', timeout: 30000});
  await light.evaluate((b) => b.click());
  // Performance opens on Explorer, which lists every database on the server: the test runs' too.
  // It keeps its tab, so choosing Advisor here keeps that list off the film.
  const panes = side.getByRole('group', {name: 'Editor pane'});
  await panes.getByRole('button', {name: 'Performance', exact: true}).evaluate((b) => b.click());
  await side.getByRole('tab', {name: 'Advisor', exact: true}).evaluate((b) => b.click());
  await side.getByRole('radio', {name: 'Covering set'}).waitFor({timeout: 30000});
  const sql = panes.getByRole('button', {name: 'SQL', exact: true});
  await sql.evaluate((b) => b.click());
  const con = side.locator('.sql-console'), editor = con.locator('.cm-content');
  await editor.waitFor({timeout: 30000});
  // The film opens on the query and its rows, not on an empty editor and its suggestions.
  await editor.evaluate((e) => e.focus());
  await d.page.keyboard.insertText(QUERY);
  await d.page.keyboard.press('Escape');
  await con.getByRole('button', {name: /^Run/}).evaluate((b) => b.click());
  await con.getByText(/Statement 1 · 101 rows/).waitFor({timeout: 30000});
  await d.cf().waitForFunction(() => typeof window.consoleSet === 'function', null, {timeout: 30000});
}

export default async function run(d) {
  const stage = stageClient(d);
  const cf = () => d.cf();
  const side = sideFrame(d);
  const con = side.locator('.sql-console');
  const cut = async (change) => {
    await d.unfocus({ms: 250});
    await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
    await d.clearLabels();
    try { await change(); } finally { await d.sleep(250); await d.page.evaluate(() => window.__stage.uncover()); await d.sleep(180); }
  };
  const solo = () => d.page.evaluate(() => window.__stage.solo());
  const runQuery = async () => {
    await d.click(con.getByRole('button', {name: /^Run/}), {after: 200});
    await side.waitForFunction(() => !/Running/.test(document.querySelector('.sql-console').innerText), null, {timeout: 30000});
    const status = await con.getByText(/Statement 1 · 101 rows · [\d.,]+ m?s/).innerText({timeout: 30000});
    const [, n, unit] = /· ([\d.,]+) (m?s)/.exec(status);
    return Number(n.replace(',', '')) * (unit === 's' ? 1000 : 1);
  };
  // SQL Server's page count for the query, beside the app.
  const readPages = async (runs) => {
    await d.click(cf().getByRole('button', {name: /^Run/}), {after: 100});
    await cf().waitForFunction((n) => window.consoleRuns === n, runs, {timeout: 30000});
    await d.hideCursor();
    return (await cf().evaluate(() => window.consoleLast)).total;
  };
  const pane = (name) => side.getByRole('group', {name: 'Editor pane'}).getByRole('button', {name, exact: true});
  const explain = async () => {
    await d.click(con.getByRole('button', {name: 'Explain', exact: true}), {after: 300});
    const plan = side.getByRole('dialog', {name: /Estimated plan/});
    await plan.locator('.react-flow__node').nth(3).waitFor({timeout: 20000});
    await d.hideCursor();
    return plan;
  };

  const [ada] = (await stage.act('sql-rows', {sql: 'SELECT c.name AS name, COUNT(*) AS orders FROM customers c JOIN orders o ON o.customer_id = c.id WHERE c.id = 1 GROUP BY c.name'})).rows;
  must(ada.name === 'Ada Park' && Number(ada.orders) === 51, `Ada Park has 51 orders (${JSON.stringify(ada)})`);
  const [size] = (await stage.act('sql-rows', {sql: 'SELECT COUNT(*) AS orders FROM orders'})).rows;
  must(Math.round(size.orders / 1e6) === 1 && size.orders >= 1e6, `a million orders (${size.orders})`);

  // --- 1. Ada's order history -----------------------------------------------------------------
  const editor = con.locator('.cm-content');
  const n1 = d.say('n1', {wait: false});
  await (await openOn(d, editor)).done;
  const slowMs = await runQuery();
  await d.hideCursor();
  await n1;

  // --- 2. What SQL Server read ----------------------------------------------------------------
  const n2 = d.say('n2', {wait: false});
  await d.sleep(2600);
  await cut(async () => {
    await cf().evaluate((c) => window.consoleSet(c), READS);
    await split(d, '', 0.5);
  });
  await d.sleep(300);
  const before = await readPages(1);
  must(before > 11500 && before < 12000, `almost 12,000 pages (${before})`);
  must(Math.round(before * 8 / 1024) === 93, `about 93 megabytes (${before})`);
  await n2;
  await d.say('n2b');

  // --- 3. Why ---------------------------------------------------------------------------------
  const rows = (await cf().evaluate(() => window.consoleLast)).rows;
  must(rows[1].table === 'order_items' && rows[2].table === 'orders', `two tables make up the reads (${JSON.stringify(rows)})`);
  const keys = (await stage.act('sql-rows', {sql: "SELECT COUNT(*) AS n FROM sys.indexes WHERE OBJECT_NAME(object_id) IN ('orders', 'order_items') AND is_primary_key = 0"})).rows[0];
  must(Number(keys.n) === 0, `orders and order_items have only their primary keys (${keys.n} other indexes)`);
  const n3 = d.say('n3', {wait: false});
  await cf().evaluate(() => document.querySelectorAll('tr:nth-child(n+3):nth-child(-n+4) td').forEach((td) => td.classList.add('hit')));
  await d.frame([onPage(d, {x: 0, y: 130, width: 640, height: 360})], {pad: 0, ms: 800});
  await n3;

  // --- 4. The plan ----------------------------------------------------------------------------
  await cut(solo);
  const n4 = d.say('n4', {wait: false});
  const visits = stage.act('workload', {sql: QUERY, times: 20}); // the shop's page, opened a few times
  const plan = await explain();
  const planText = await plan.innerText();
  must(/index on dbo\.orders \(customer_id\)/.test(planText) && /index on dbo\.order_items \(order_id\)/.test(planText), `the plan names both indexes (${planText.slice(0, 500)})`);
  const scans = plan.locator('.react-flow__node').filter({hasText: /Clustered Index Scan/}).filter({hasText: /dbo\.order/});
  must(await scans.count() === 2, 'two big table scans');
  const shares = await scans.locator('.dba-plan-node__cost').allInnerTexts();
  must(shares.reduce((n, t) => n + parseFloat(t), 0) > 90, `the two scans are nearly all the estimated cost (${shares})`);
  await d.sleep(400);
  await d.frame([scans.first(), scans.last()], {pad: 60, ms: 700, max: 1.8});
  await d.sleep(2400);
  await d.frame([plan.getByText(/index on dbo\.orders/).first(), plan.getByText(/index on dbo\.order_items/).first()], {pad: 40, ms: 700, max: 1.5});
  await n4;
  await d.unfocus({ms: 300});
  await d.click(plan.getByRole('button', {name: 'Close', exact: true}), {after: 200});

  // --- 5. The advisor --------------------------------------------------------------------------
  await visits;
  const n5 = d.say('n5', {wait: false});
  await d.click(pane('Performance'), {after: 300});
  must(!/bft_/.test(await side.locator('.dba-pane').innerText()), 'no other database is on screen');
  await d.click(side.getByRole('tab', {name: 'Advisor', exact: true}), {after: 300});
  await d.click(side.getByRole('radio', {name: 'Covering set'}), {after: 200});
  await d.click(side.getByRole('button', {name: 'Analyze', exact: true}), {after: 200});
  const preview = (name) => side.getByRole('button', {name: `Preview CREATE INDEX ${name}`, exact: true});
  await preview(INDEXES[0]).waitFor({timeout: 60000});
  const offered = await side.getByRole('button', {name: /^Preview CREATE INDEX/}).evaluateAll((bs) => bs.map((b) => b.getAttribute('aria-label') || b.textContent));
  must(offered.length === 2 && INDEXES.every((n) => offered.some((o) => o.endsWith(n))), `the advisor offers exactly the two indexes (${JSON.stringify(offered)})`);
  await d.hideCursor();
  const table = side.getByRole('table', {name: 'Suggested indexes'});
  await n5;
  const n5b = d.say('n5b', {wait: false});
  await d.frame([table], {pad: 40, ms: 700, max: 1.4});
  const itemsRow = await table.getByRole('row').filter({hasText: INDEXES[0]}).innerText();
  const mib = Number((/([\d.]+) MiB/.exec(itemsRow) || [])[1]);
  must(mib > 45 && mib < 55, `about 50 megabytes for order_items (${itemsRow})`);
  await n5b;

  // --- 6. The statement ------------------------------------------------------------------------
  const dialog = side.getByRole('dialog', {name: 'Create index?'});
  const n6 = d.say('n6', {wait: false});
  await d.unfocus({ms: 300});
  await d.click(preview(INDEXES[0]), {after: 300});
  await dialog.waitFor({timeout: 10000});
  must((await dialog.innerText()).includes(`CREATE NONCLUSTERED INDEX [${INDEXES[0]}] ON [dbo].[order_items]`), 'the dialog shows the exact statement');
  await d.hideCursor();
  await d.frame([dialog], {pad: 40, ms: 700, max: 1.7});
  await n6;

  // --- 7. Both indexes -------------------------------------------------------------------------
  const n7 = d.say('n7', {wait: false});
  const create = async () => {
    await d.click(dialog.getByRole('button', {name: 'Create index', exact: true}), {after: 200});
    await dialog.waitFor({state: 'detached', timeout: 90000});
  };
  await d.unfocus({ms: 300});
  await create();
  await preview(INDEXES[0]).waitFor({state: 'detached', timeout: 90000});
  await n7;
  const n7a = d.say('n7a', {wait: false});
  await d.click(preview(INDEXES[1]), {after: 300});
  await dialog.waitFor({timeout: 10000});
  await create();
  const none = side.getByText('No index would help the statements analysed.').first();
  await none.waitFor({timeout: 90000});
  await d.hideCursor();
  await d.frame([none], {pad: 120, ms: 700, max: 1.6});
  await n7a;
  await d.say('n7b');

  // --- 8. The same query -----------------------------------------------------------------------
  await cut(async () => {
    await pane('SQL').evaluate((b) => b.click());
    await cf().evaluate(([c, was]) => window.consoleSet({...c, prior: {label: 'before', value: was, bad: true}}), [READS, before.toLocaleString('en-US')]);
    await split(d, '', 0.5);
  });
  const n8 = d.say('n8', {wait: false});
  const fastMs = await runQuery();
  must(fastMs * 4 < slowMs, `a fraction of the time (${slowMs} ms, then ${fastMs} ms)`);
  const after = await readPages(2);
  must(after > 180 && after < 200, `under 200 pages now (${after})`); // the index's layout moves it by a page or two
  await n8;
  await d.say('n8b');
  await d.hold('payoff: the page count', 700);
  await cut(solo);
  const plan2 = await explain();
  const seeks = plan2.locator('.react-flow__node').filter({hasText: /Index Seek/}).filter({hasText: /ix_order/});
  must(await seeks.count() === 2, 'two index seeks');
  const n8c = d.say('n8c', {wait: false});
  await d.frame([seeks.first(), seeks.last()], {pad: 60, ms: 700, max: 1.8});
  await n8c;

  await d.hold('two index seeks where the scans were', 700);
  d.mark('tagline');
}

async function waitSide(d) {
  for (let i = 0; i < 300; i++) {
    const f = sideFrame(d);
    if (f && /:5372\//.test(f.url())) return f;
    await d.sleep(100);
  }
  throw new Error('take: the side frame never loaded');
}
