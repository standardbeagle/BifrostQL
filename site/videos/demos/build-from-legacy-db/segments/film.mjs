// build-from-legacy-db: one continuous take on the stage's frame page, in
// three beats: the legacy database; one command that answers GraphQL and opens
// the table in an editor; rules in metadata that the server enforces.
//
// Everything on screen is live: the schema page reads the seeded SQL Server
// database, the desktop UI and the BifrostQL host start on camera (their ready
// times are measured and shown), the console's Run button sends a real request
// each time it is pressed, the web screen is real code on @bifrostql/react, and
// the SQL is a real query. The lane shows only commands this take ran, with
// their real output. The take throws when a claim does not hold.
import {stageClient, showMain, preloadSide, split, sideFrame, dblclick, Lane, secs} from '../../../stage/take.mjs';

const UI = 'http://127.0.0.1:5322';
const APP = 'http://127.0.0.1:5324';
const LANE_W = 820;

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };

export default async function run(d) {
  const stage = stageClient(d);
  const st = await stage.state();
  const CONSOLE = `${stage.base}/console`;
  const lane = new Lane(d, {title: 'Terminal · scripted take, real output', maxLines: 8});
  const cf = () => d.cf();
  // After a click, the cursor goes to the corner, off the evidence.
  const park = async () => { const v = d.page.viewportSize(); await d.moveTo(v.width - 24, v.height - 24, {ms: 450}); };
  // Cut to a new layout under a still of the current frame (no blank frames).
  const cut = async (change) => {
    await d.unfocus({ms: 0});
    await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
    try { await change(); } finally { await d.sleep(200); await d.page.evaluate(() => window.__stage.uncover()); await d.sleep(260); }
  };
  // The row the whole film follows: the first Cleveland stock row.
  const [{i: item, q: qty0}] = await sqlRows(stage, "SELECT TOP 1 ItemNo AS i, QtyOnHand AS q FROM dbo.tblStock WHERE WhseCode='CLE' AND DeletedDt IS NULL ORDER BY ItemNo");
  const qty1 = Number(qty0) + 25;
  // The narration says the numbers out loud.
  must(Number(qty0) === 41 && qty1 === 66, `the film's row has 41 on hand (got ${qty0})`);

  // --- 1. The pain: the legacy database ------------------------------------------
  await d.stage();
  // Off camera, the web screen loads once now so Vite has compiled it by the
  // time it is shown (its host is not up yet; the editor replaces it here).
  await preloadSide(d, `${APP}/`, 0.45);
  must(st.db.tables === 6 && st.db.rows > 10000, `seeded legacy db (${st.db.tables} tables, ${st.db.rows} rows)`);
  const n1 = d.say('n1', {wait: false});
  const stockCard = cf().locator('[data-table="tblStock"]');
  const pushed = d.push(stockCard, {scale: 1.6, ms: 3200});
  await d.sleep(1500);
  await d.label(stockCard.locator('header b'), 'since 2010', {tone: 'warn'});
  await pushed;
  await n1;
  await d.clearLabels();

  // --- 2. No code: one command, GraphQL and the editor -----------------------------
  await d.unfocus({ms: 500});
  await lane.open(LANE_W);
  const n2 = d.say('n2', {wait: false});
  const ui = await stage.act('start-ui');
  await lane.call(ui.command);
  await lane.ok(`ready in ${secs(ui.readyMs)} · GraphQL at /graphql`);
  must(ui.readyMs < 10000, `desktop UI ready in ${ui.readyMs} ms`);
  // Off camera, the editor opens on the right at its split width (it starts on
  // the command's database): the stock table, filtered to the film's item.
  await preloadSide(d, `${UI}/tblStock`, 0.45);
  const side = await waitSide(d, (f) => f.url().startsWith(UI));
  const sideRow = () => side.locator('tbody tr', {hasText: 'Cleveland'}).first();
  const sideQty = () => sideRow().locator('td').nth(4);
  await openStock(side, item);
  must(Number((await sideQty().innerText()).trim()) === Number(qty0), `editor shows ${qty0} for CLE/${item}`);
  await n2;

  // The console on the left, the editor on the right, in one cut.
  await lane.close();
  const gq = `{ tblStock(filter: {\n    whseCode: { _eq: "CLE" }\n    itemNo: { _eq: "${item}" } })\n  { data { itemNo qtyOnHand } } }`;
  await cut(async () => {
    await showMain(d, CONSOLE, () => typeof window.consoleSet === 'function', {cover: false});
    await cf().evaluate((c) => window.consoleSet(c), {title: 'GraphQL', endpoint: `POST ${UI.replace('http://', '')}/graphql`,
      action: 'graphql-ui', request: gq, hero: {path: 'data.tblStock.data.0.qtyOnHand', label: 'qtyOnHand'}});
    await split(d, `${UI}/tblStock`, 0.45);
  });
  const runBtn = cf().getByRole('button', {name: /^Run/});
  const hero = cf().getByTestId('hero');
  const runs = async (n) => cf().waitForFunction((k) => window.consoleRuns === k, n, {timeout: 15000});
  const n3 = d.say('n3', {wait: false});
  await d.sleep(400);
  await d.click(runBtn, {after: 200});
  await runs(1);
  const a1 = await cf().evaluate(() => window.consoleLast);
  must(Number(a1?.data?.tblStock?.data?.[0]?.qtyOnHand) === Number(qty0), `GraphQL answers ${qty0} (${JSON.stringify(a1).slice(0, 200)})`);
  await park();
  await d.sleep(1200);
  await d.label(sideQty(), String(qty0), {tone: 'good'});
  await n3;
  await d.clearLabels();

  // Change it in the editor (double-click the cell, type, Enter, Save all).
  const n4 = d.say('n4', {wait: false});
  await d.frame([sideRow().locator('td').nth(1), sideQty()], {pad: 50, ms: 700});
  await dblclick(d, sideQty());
  await sideQty().locator('input').waitFor({timeout: 5000});
  await d.page.keyboard.press('ControlOrMeta+A');
  await d.page.keyboard.type(String(qty1), {delay: 90});
  await d.page.keyboard.press('Enter');
  await d.sleep(250);
  await d.click(side.getByRole('button', {name: 'Save all'}), {after: 300});
  await side.getByRole('button', {name: 'Save all'}).waitFor({state: 'detached', timeout: 15000});
  await side.waitForFunction(([r, v]) => {
    const td = [...document.querySelectorAll('tbody tr')].find((tr) => tr.textContent.includes(r))?.querySelectorAll('td')[4];
    return td && td.textContent.trim() === String(v);
  }, ['Cleveland', qty1], {timeout: 15000});
  await n4;
  // Run the same query again: a real re-run, no reload.
  await d.unfocus({ms: 500});
  const n4b = d.say('n4b', {wait: false});
  await d.click(runBtn, {after: 200});
  await runs(2);
  const a2 = await cf().evaluate(() => window.consoleLast);
  must(Number(a2?.data?.tblStock?.data?.[0]?.qtyOnHand) === qty1, `GraphQL answers ${qty1} after the save (${JSON.stringify(a2).slice(0, 200)})`);
  await park();
  await d.label(sideQty(), String(qty1), {tone: 'good'});
  await n4b;
  const [{q: sqlQty}] = await sqlRows(stage, `SELECT QtyOnHand AS q FROM dbo.tblStock WHERE WhseCode='CLE' AND ItemNo='${item}'`);
  must(Number(sqlQty) === qty1, `SQL has ${qty1} for CLE/${item} (got ${sqlQty})`);
  const n5 = d.say('n5', {wait: false});
  await d.badge(`SQL Server: ${sqlQty}`, `SELECT QtyOnHand FROM dbo.tblStock · CLE / ${item}`, {tone: 'good', mode: 'stamp', at: 'bottom', holdMs: 2800});
  // The host starts while the payoff holds.
  const host = await stage.act('start-host');
  must(host.readyMs < 15000, `host ready in ${host.readyMs} ms`);
  await n5;
  await d.hold('payoff: the same 66 in GraphQL, the editor and SQL', 1500);
  await d.clearLabels();

  // --- 3. Rules in metadata, enforced by the server ------------------------------------
  // The host's settings, full width, with the command that started it.
  await cut(async () => {
    await d.page.evaluate(() => window.__stage.unsplit());
    await showMain(d, `${stage.base}/settings`, () => !!document.querySelector('[data-mark="2"]'), {cover: false});
  });
  // Meanwhile the web screen loads off camera on the right, on the new host.
  await preloadSide(d, `${APP}/`, 0.45);
  const n6 = d.say('n6', {wait: false});
  must((await cf().getByTestId('run-line').innerText()).includes('ready in'), 'settings page shows the host command and its ready time');
  await d.label(cf().getByTestId('run-line'), 'the host, started on camera', {tone: 'info'});
  const app = await waitSide(d, (f) => f.url().startsWith(APP));
  await app.waitForFunction(() => [...document.querySelectorAll('th')].some((t) => t.textContent.includes('On hand')), null, {timeout: 20000, polling: 250})
    .catch(async (e) => { throw new Error(`take: web screen has no 'On hand' heading (${app.url()}: ${(await app.locator('body').innerText().catch(() => '?')).slice(0, 300)})`); });
  const heads = await app.locator('th').allInnerTexts();
  must(heads.some((h) => h.includes('Reorder at') && h.includes('🔒')), `Reorder at is locked (${heads.join('|')})`);
  await d.sleep(2600);
  await d.clearLabels();
  // Each rule lights up beside its effect on the web screen.
  await split(d, `${APP}/`, 0.45);
  const mark = (i) => cf().evaluate((k) => window.mark(k), i);
  const effects = [
    [app.locator('th', {hasText: 'On hand'}), 'On hand', 'info'],
    [app.locator('th', {hasText: 'Reorder at'}), 'locked', 'warn'],
    [app.getByRole('button', {name: `Remove ${item}`}), 'soft delete', 'info'],
  ];
  await d.sleep(900);
  for (const [i, [target, text, tone]] of effects.entries()) {
    await mark(i);
    await d.label(target, text, {tone, only: true});
    await d.sleep(850);
  }
  await n6;
  await d.clearLabels();

  // The web screen's source: the hooks, and where headings and locks come from.
  await cut(async () => {
    await d.page.evaluate(() => window.__stage.unsplit());
    await showMain(d, `${stage.base}/source`, () => !!document.querySelector('[data-mark="1"]'), {cover: false});
  });
  const n7 = d.say('n7', {wait: false});
  await d.frame([cf().locator('.l').first(), cf().locator('.l').last(), cf().locator('[data-mark="0"]')], {pad: 40, ms: 700});
  await d.sleep(2600);
  await mark(0);
  await d.sleep(900);
  await mark(1);
  await n7;

  // The console comes back on the left, now pointed at the host.
  const mq = `mutation {\n  tblStock(update: {\n    whseCode: "CLE", itemNo: "${item}"\n    reorderPt: 5 })\n}`;
  await cut(async () => {
    await showMain(d, CONSOLE, () => typeof window.consoleSet === 'function', {cover: false});
    await cf().evaluate((c) => window.consoleSet(c), {title: 'GraphQL', endpoint: 'POST 127.0.0.1:5323/graphql',
      action: 'graphql-host', request: mq, hero: {path: 'errors.0.message'}});
    await split(d, `${APP}/`, 0.45);
  });
  const n8 = d.say('n8', {wait: false});
  await d.focus(cf().locator('#req'), {scale: 1.5, ms: 700});
  await d.label(cf().locator('#req'), 'reorderPt: 5', {tone: 'warn'});
  await n8;
  await d.clearLabels();
  await d.unfocus({ms: 300});
  await d.click(runBtn, {after: 150});
  const n8b = d.say('n8b', {wait: false});
  await runs(1);
  const probe = await cf().evaluate(() => window.consoleLast);
  must(probe.errors?.length && /reorderPt/.test(probe.errors[0].message), `host refuses reorderPt writes (${JSON.stringify(probe).slice(0, 200)})`);
  await park();
  await d.focus(hero, {scale: 1.45, ms: 700});
  await n8b;
  await d.hold('payoff: the refusal', 1600);

  // Soft delete: remove the row on the right, then read it from SQL on the left.
  const appRow = () => app.locator(`tr[data-row="${item}"]`);
  const countEl = app.getByTestId('row-count');
  const countBefore = (await countEl.innerText()).trim();
  const n9 = d.say('n9', {wait: false});
  await d.frame([countEl, appRow().locator('td').first(), app.getByRole('button', {name: `Remove ${item}`})], {pad: 40, ms: 700});
  await d.click(app.getByRole('button', {name: `Remove ${item}`}), {after: 300});
  await appRow().waitFor({state: 'detached', timeout: 10000});
  await park();
  const countAfter = (await countEl.innerText()).trim();
  must(countAfter !== countBefore, `row count changed (${countBefore} → ${countAfter})`);
  await d.label(countEl, `${countBefore} → ${countAfter}`, {tone: 'good'});
  await n9;
  await d.clearLabels();
  const sql = `SELECT ItemNo, QtyOnHand, DeletedDt\n  FROM dbo.tblStock\n WHERE WhseCode = 'CLE'\n   AND ItemNo = '${item}'`;
  await cf().evaluate((c) => window.consoleSet(c), {title: 'SQL Server', endpoint: 'sqlcmd · HartwellOps', action: 'sql-rows',
    request: sql, hero: {column: 'DeletedDt'}});
  await d.unfocus({ms: 400});
  const n9b = d.say('n9b', {wait: false});
  await d.click(runBtn, {after: 150});
  await runs(2);
  const del = await cf().evaluate(() => window.consoleLast);
  must(del.rows?.length === 1 && del.rows[0].DeletedDt && del.rows[0].DeletedDt !== 'NULL', `row still in SQL with DeletedDt (${JSON.stringify(del)})`);
  must(Number(del.rows[0].QtyOnHand) === qty1, `the removed row is the one edited to ${qty1}`);
  await park();
  await d.frame([cf().locator('#res table'), hero], {pad: 30, ms: 700});
  await n9b;
  await d.hold('payoff: DeletedDt', 2000);
  d.mark('tagline');
}

// The side frame, once it exists (and, with `ok`, once it shows the right app).
async function waitSide(d, ok = () => true) {
  for (let i = 0; i < 200; i++) {
    const f = sideFrame(d);
    if (f && ok(f)) return f;
    await d.sleep(100);
  }
  throw new Error('take: side frame never loaded');
}

// The editor's stock grid (the URL names the table), filtered to one item,
// sidebar closed, scrolled to the quantity column. Off camera (raw Playwright
// events, not d.click).
async function openStock(side, item) {
  await side.locator('tbody tr', {hasText: 'Cleveland'}).first().waitFor({state: 'attached', timeout: 20000});
  const colPick = side.getByRole('banner').getByRole('combobox');
  await colPick.selectOption({label: 'Item No'}).catch(async () => {
    await colPick.dispatchEvent('click');
    await side.getByRole('option', {name: 'Item No', exact: true}).dispatchEvent('click');
  });
  await side.getByPlaceholder('Search...').fill(item);
  await side.getByPlaceholder('Search...').press('Enter');
  await side.getByText(/^Page 1 of 1$/).waitFor({state: 'attached', timeout: 15000});
  if (await side.getByRole('navigation', {name: 'Tables'}).isVisible()) await side.getByRole('button', {name: 'Toggle sidebar'}).dispatchEvent('click');
  await side.waitForTimeout(400);
  const qty = side.locator('tbody tr', {hasText: 'Cleveland'}).first().locator('td').nth(4);
  await qty.evaluate((td) => td.scrollIntoView({block: 'nearest', inline: 'nearest'}));
}

// Run SQL through the stage (the console's own action) and return its rows.
async function sqlRows(stage, sql) {
  return (await stage.act('sql-rows', {sql})).rows;
}
