// coding-assistant: one continuous take on the stage's frame page.
//
//   1. Sam asks a coding assistant for a report query; it has never seen the database.
//   2. That query, run in SQL Server: the server's own error.
//   3. The project's .mcp.json, one server.
//   4. The same request: the assistant looks at the tables first.
//   5. Its query, run in SQL Server: the report.
//
// Both sessions and both runs are real (see upstream.mjs); the take shows
// their steps at the voice's pace and stops when one did not go the way the
// voice says.
import {showMain, stageClient} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
// ms into a line at which each thing it names appears.
const CUES = {guess: 3700, run: 300, server: 4800, client: [1100, 8400], looks: 2000, links: 6600, writes: 1200, limit: 800};

export default async function run(d) {
  const stage = stageClient(d);
  const {sessions: {alone, connected}, queries} = await stage.state();
  const at = (p) => `${stage.base}${p}`;
  const cf = () => d.cf();
  const beat = (id) => {
    const start = Date.now();
    return {said: d.say(id, {wait: false}), at: (ms) => d.sleep(Math.max(0, ms - (Date.now() - start)))};
  };
  const cut = async (change) => {
    await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
    await d.unfocus({ms: 0});
    try { await change(); } finally { await d.sleep(150); await d.page.evaluate(() => window.__stage.uncover()); await d.sleep(260); }
  };
  const page = (path, ready) => showMain(d, at(path), ready, {cover: false});
  const session = async (path, s) => { await page(path, () => typeof window.session === 'function'); await cf().evaluate((x) => window.session(x), s.steps); };
  const step = (n, from = 0) => cf().evaluate((a) => window.step(a[0], 0, a[1]), [n, from]);
  const answer = (s) => step(s.steps.length, s.steps.length - 1);
  const console_ = (request) => cut(async () => {
    await page('/sql', () => typeof window.consoleSet === 'function');
    await cf().evaluate((x) => window.consoleSet(x), {title: 'SQL Server · Shop', endpoint: "the assistant's query", action: 'sql-pasted', text: true, request});
  });
  const press = async () => {
    await cf().evaluate(() => document.getElementById('run').click());
    await cf().waitForFunction(() => window.consoleRuns === 1, null, {timeout: 15000});
    return cf().evaluate(() => window.consoleLast);
  };

  // What the voice claims about the sessions.
  must(alone.steps.every((s) => s.t !== 'call'), 'the first session has no tool to call');
  const looked = connected.steps.filter((s) => s.t === 'call').map((s) => s.tool);
  must(looked[0] === 'bifrost_schema_overview', `the second session looks at the tables first (${looked})`);
  must(/order_items/.test(queries.connected) && /JOIN/i.test(queries.connected) && /\bprice\b/.test(queries.connected), `its query joins order_items to products and takes their price (${queries.connected})`);

  // --- 1. A query from nothing -----------------------------------------------------------------
  await cf().waitForFunction(() => typeof window.session === 'function', null, {timeout: 20000});
  await cf().evaluate((s) => window.session(s), alone.steps);
  await step(1);
  await d.stage();
  await d.hideCursor();
  const n1 = beat('n1');
  const opened = d.push({x: 0, y: 0, width: 1280, height: 720}, {from: {x: 0, y: 0, width: 680, height: 383}, ms: 3000, scale: 1});
  await opened;
  await n1.at(CUES.guess);
  await answer(alone);
  d.mark('guess');
  await n1.said;

  // --- 2. SQL Server's answer to it --------------------------------------------------------------
  await console_(queries.alone);
  const n2 = beat('n2');
  await n2.at(CUES.run);
  const refused = await press();
  must(/Invalid object name/.test(refused.text || ''), `SQL Server has no table by the guessed name (${JSON.stringify(refused).slice(0, 300)})`);
  // The message is two short lines at the top of a box as wide as the page, so the camera goes to the
  // page's left part, down to those lines. d.box measures in the recorder's own pixels (the page is enlarged).
  // The caption bar lies over the picture's last 76 pixels, so the lines end above it.
  const LINES = 90, BAR = 76;
  const box = await d.box(cf().locator('#res'));
  await d.push({x: 0, y: Math.max(0, box.y + LINES + BAR - 500), width: 890, height: 500}, {ms: 900, pad: 0, wait: true});
  const shown = await d.box(cf().locator('#res')), pane = d.pane();
  must(shown.y > pane.y && shown.y + 1.44 * LINES < pane.y + pane.height - BAR, `the refusal is in the picture (${JSON.stringify({shown, pane})})`);
  d.mark('refused');
  await n2.said;

  // --- 3. One server in the project ------------------------------------------------------------------
  const n3 = beat('n3');
  await n3.at(CUES.server);
  await cut(() => page('/client', () => !!document.querySelector('[data-mark="1"]')));
  await n3.said;
  const n4 = beat('n4');
  const light = (k) => cf().evaluate((m) => document.querySelectorAll('.l').forEach((l) => l.classList.toggle('on', l.dataset.mark === String(m))), k);
  for (const [k, ms] of CUES.client.entries()) { await n4.at(ms); await light(k); }
  d.mark('client');
  await n4.said;

  // --- 4. The same request ------------------------------------------------------------------------------
  await cut(async () => { await session('/session', connected); await step(1); });
  const n5 = beat('n5');
  await n5.at(CUES.looks);
  const overview = connected.steps.findIndex((s) => s.t === 'call') + 1;
  await step(overview); await d.sleep(500); await step(overview + 1);
  await cf().evaluate(() => window.hit(['customers  ', 'orders  ', 'order_items  ', 'products  ']));
  await n5.at(CUES.links);
  must(await cf().evaluate(() => window.hit(['order_id -> orders.id', 'product_id -> products.id', 'customer_id -> customers.id'])) > 0, 'the overview shows how the tables connect');
  d.mark('looks');
  await n5.said;
  const n6 = beat('n6');
  for (let n = overview + 2; n < connected.steps.length; n++) { await step(n); await d.sleep(Math.min(300, CUES.writes / connected.steps.length)); }
  await answer(connected);
  // The join itself, from the query: the table's real name and the columns that connect it.
  const join = queries.connected.split('\n').map((l) => l.trim()).filter((l) => /order_items|^ON .*product_id/i.test(l));
  must(await cf().evaluate((w) => window.hit(w), join) > 0, `the query's join is marked (${JSON.stringify(join)})`);
  await d.frame([cf().locator('.s.on pre').first()], {pad: 30, ms: 900, max: 1.5});
  d.mark('query');
  await n6.said;

  // --- 5. The report -----------------------------------------------------------------------------------------
  await console_(queries.connected);
  const n7 = d.say('n7', {wait: false});
  await d.sleep(500);
  const report = await press();
  const cells = (report.rows || []).map((r) => Object.values(r).join(' '));
  must(cells.length === 3 && /Trail tent.*498/.test(cells[0]) && /Camp stove.*258/.test(cells[1]) && /Headlamp.*96/.test(cells[2]), `tent 498, stove 258, headlamp 96 (${JSON.stringify(report).slice(0, 400)})`);
  await d.frame([cf().locator('#res table')], {pad: 20, ms: 1000, max: 1.8});
  d.mark('report');
  await n7;
  await d.hold('payoff: the report runs', 600);

  // --- 6. What it may do ----------------------------------------------------------------------------------------
  await cut(() => page('/program', () => !!document.querySelector('[data-mark="0"]')));
  const n8 = beat('n8');
  await n8.at(CUES.limit); await light(0);
  await d.frame([cf().locator('[data-mark="0"]')], {pad: 160, ms: 1400, max: 1.3});
  d.mark('read-only');
  await n8.said;
  await d.sleep(500);
  d.mark('tagline');
}
